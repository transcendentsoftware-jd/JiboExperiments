import { createHash, KeyObject, randomUUID } from 'node:crypto';
import { DatabaseSync } from 'node:sqlite';
import { verifyStartupLabOffer, verifyStoredStartupLabPackage } from './verify-startup-ota-lab.mjs';

const baselineVersion = '0.3.0';
const candidateVersion = '0.3.1';
const sha256 = (value) => createHash('sha256').update(value).digest('hex');

// This is a host-only store for the Startup package trial. The caller provides
// the trusted release pin, public key and generation, and boot observations.
export function openStartupLabStore({ databasePath, baselinePackage, baselineSha256, publicKey, keyGeneration = 0, profile }) {
    if (!Buffer.isBuffer(baselinePackage) || !baselinePackage.length || baselinePackage.length > 4 * 1024 * 1024 ||
        sha256(baselinePackage) !== baselineSha256) {
        throw new Error('Startup baseline does not match its trusted pin.');
    }
    if (!(publicKey instanceof KeyObject) || publicKey.type !== 'public' ||
        publicKey.asymmetricKeyType !== 'ed25519' || !Number.isSafeInteger(keyGeneration) || keyGeneration < 0) {
        throw new Error('Invalid Startup signing trust configuration.');
    }
    const keyFingerprint = sha256(publicKey.export({ type: 'spki', format: 'der' }));

    const db = new DatabaseSync(databasePath);
    try {
        db.exec('PRAGMA busy_timeout = 5000; PRAGMA synchronous = FULL;');
        transaction(() => {
            db.exec(`
                CREATE TABLE IF NOT EXISTS startup_lab (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    baseline BLOB NOT NULL,
                    phase TEXT NOT NULL CHECK (phase IN ('baseline', 'staged', 'booting', 'confirmed')),
                    confirmed_sequence INTEGER NOT NULL,
                    withdrawn_sequence INTEGER NOT NULL DEFAULT 0,
                    candidate BLOB,
                    candidate_digest TEXT,
                    metadata BLOB,
                    signature BLOB,
                    sequence INTEGER,
                    boot_id TEXT
                );
                CREATE TABLE IF NOT EXISTS startup_lab_trust (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    generation INTEGER NOT NULL CHECK (generation >= 0),
                    fingerprint TEXT NOT NULL
                );
            `);
            db.prepare(`
                INSERT INTO startup_lab (id, baseline, phase, confirmed_sequence)
                VALUES (1, ?, 'baseline', 0) ON CONFLICT(id) DO NOTHING
            `).run(baselinePackage);
            verifyBaseline(db.prepare('SELECT baseline FROM startup_lab WHERE id = 1').get());
            const stored = db.prepare('SELECT generation, fingerprint FROM startup_lab_trust WHERE id = 1').get();
            if (stored && (keyGeneration < stored.generation ||
                (keyGeneration === stored.generation && keyFingerprint !== stored.fingerprint))) {
                throw new Error('Startup signing trust is stale or conflicting.');
            }
            db.prepare(`
                INSERT INTO startup_lab_trust (id, generation, fingerprint) VALUES (1, ?, ?)
                ON CONFLICT(id) DO UPDATE SET generation = excluded.generation, fingerprint = excluded.fingerprint
                WHERE startup_lab_trust.generation < excluded.generation
            `).run(keyGeneration, keyFingerprint);
        });
    } catch (error) {
        db.close();
        throw error;
    }

    const read = db.prepare('SELECT * FROM startup_lab WHERE id = 1');
    const readTrust = db.prepare('SELECT generation, fingerprint FROM startup_lab_trust WHERE id = 1');
    const clearCandidate = db.prepare(`
        UPDATE startup_lab SET phase = 'baseline', candidate = NULL, candidate_digest = NULL,
          metadata = NULL, signature = NULL, sequence = NULL, boot_id = NULL WHERE id = 1
    `);
    const withdrawCandidate = db.prepare(`
        UPDATE startup_lab SET withdrawn_sequence = MAX(withdrawn_sequence, COALESCE(sequence, 0))
        WHERE id = 1
    `);

    // A failed or abandoned boot locally withdraws the offer. Keep the
    // replay floor and baseline selection in the same transaction.
    function withdrawAndClear(state) {
        verifyBaseline(state);
        withdrawCandidate.run();
        clearCandidate.run();
    }

    function verifyBaseline(state) {
        if (sha256(state.baseline) !== baselineSha256) {
            throw new Error('The stored Startup baseline differs from the trusted pin.');
        }
    }

    function transaction(action) {
        db.exec('BEGIN IMMEDIATE');
        try {
            const result = action();
            db.exec('COMMIT');
            return result;
        } catch (error) {
            db.exec('ROLLBACK');
            throw error;
        }
    }

    function withCurrentTrust(action) {
        return transaction(() => {
            const stored = readTrust.get();
            if (stored?.generation !== keyGeneration || stored.fingerprint !== keyFingerprint)
                throw new Error('Startup signing trust changed. Reopen the lab store.');
            return action(read.get());
        });
    }

    function check(offer, state, conditions) {
        return verifyStartupLabOffer({
            ...offer, publicKey, profile,
            optedIn: conditions.optedIn, converted: conditions.converted, nowMs: conditions.nowMs,
            installedVersion: state.phase === 'confirmed' ? candidateVersion : baselineVersion,
            confirmedSequence: Math.max(state.confirmed_sequence, state.withdrawn_sequence)
        });
    }

    function verifiedCandidate(state) {
        if (!(state.metadata instanceof Uint8Array) || !(state.signature instanceof Uint8Array) ||
            !(state.candidate instanceof Uint8Array)) return null;
        const packageBytes = Buffer.from(state.candidate);
        const decision = verifyStoredStartupLabPackage({
            metadata: Buffer.from(state.metadata), signature: Buffer.from(state.signature), packageBytes, publicKey
        });
        const sequence = state.phase === 'confirmed' ? state.confirmed_sequence : state.sequence;
        return decision.accepted && decision.sequence === sequence ? packageBytes : null;
    }

    return {
        stage(offer, conditions) {
            return withCurrentTrust((state) => {
                if (state.phase === 'staged' || state.phase === 'booting') {
                    return { accepted: false, reason: 'trial-pending' };
                }
                const decision = check(offer, state, conditions);
                if (!decision.accepted) return decision;
                db.prepare(`
                    UPDATE startup_lab SET phase = 'staged', candidate = ?, candidate_digest = ?,
                      metadata = ?, signature = ?, sequence = ?, boot_id = NULL WHERE id = 1
                `).run(offer.packageBytes, sha256(offer.packageBytes), offer.metadata, offer.signature, decision.sequence);
                return decision;
            });
        },

        beginBoot(conditions) {
            return withCurrentTrust((state) => {
                if (state.phase === 'booting') {
                    withdrawAndClear(state);
                    return { trialStarted: false, reason: 'unconfirmed-boot-restored' };
                }
                if (state.phase === 'confirmed') {
                    if (verifiedCandidate(state)) {
                        return { trialStarted: false, reason: 'confirmed-release' };
                    }
                    verifyBaseline(state);
                    clearCandidate.run();
                    return { trialStarted: false, reason: 'confirmed-package-mismatch',
                        baselineRestored: true, confirmedSequence: state.confirmed_sequence };
                }
                if (state.phase !== 'staged') return { trialStarted: false, reason: 'no-staged-trial' };
                if (!(state.candidate instanceof Uint8Array) || sha256(state.candidate) !== state.candidate_digest ||
                    !verifiedCandidate(state)) {
                    withdrawAndClear(state);
                    return { trialStarted: false, reason: 'staged-record-mismatch', baselineRestored: true };
                }
                const decision = check({
                    metadata: Buffer.from(state.metadata),
                    signature: Buffer.from(state.signature),
                    packageBytes: Buffer.from(state.candidate)
                }, state, conditions);
                if (!decision.accepted) {
                    withdrawAndClear(state);
                    return { trialStarted: false, reason: decision.reason };
                }
                const bootId = randomUUID();
                db.prepare("UPDATE startup_lab SET phase = 'booting', boot_id = ? WHERE id = 1").run(bootId);
                return { trialStarted: true, bootId, version: decision.version };
            });
        },

        finishBoot(bootId, healthy) {
            return withCurrentTrust((state) => {
                if (state.phase !== 'booting' || state.boot_id !== bootId || typeof healthy !== 'boolean') {
                    return { accepted: false, reason: 'boot-observation-mismatch' };
                }
                if (!healthy) {
                    withdrawAndClear(state);
                    return { accepted: true, baselineRestored: true };
                }
                if (!verifiedCandidate(state)) {
                    withdrawAndClear(state);
                    return { accepted: false, baselineRestored: true, reason: 'package-mismatch' };
                }
                db.prepare(`
                    UPDATE startup_lab SET phase = 'confirmed', confirmed_sequence = sequence,
                      boot_id = NULL WHERE id = 1
                `).run();
                return { accepted: true, confirmedSequence: state.sequence };
            });
        },

        selectedPackage() {
            return withCurrentTrust((state) => {
                const active = state.phase === 'booting' || state.phase === 'confirmed';
                const bytes = active ? verifiedCandidate(state) : Buffer.from(state.baseline);
                if (!bytes || (!active && sha256(bytes) !== baselineSha256)) {
                    throw new Error('The selected Startup package failed its integrity check.');
                }
                return { version: active ? candidateVersion : baselineVersion, bytes };
            });
        },

        restoreBaseline() {
            return withCurrentTrust((state) => {
                if (state.phase === 'staged' || state.phase === 'booting') {
                    withdrawAndClear(state);
                } else {
                    verifyBaseline(state);
                    clearCandidate.run();
                }
                return { baselineRestored: true, confirmedSequence: state.confirmed_sequence };
            });
        },

        withdrawStagedOffer() {
            return withCurrentTrust((state) => {
                const booting = state.phase === 'booting';
                if (state.phase !== 'staged' && !booting) return { stagedOfferWithdrawn: false };
                withdrawAndClear(state);
                return booting ? { stagedOfferWithdrawn: true, baselineRestored: true } : { stagedOfferWithdrawn: true };
            });
        },

        close() { db.close(); }
    };
}
