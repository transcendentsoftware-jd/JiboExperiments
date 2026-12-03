import { createHash, KeyObject, randomUUID, verify } from 'node:crypto';
import { DatabaseSync } from 'node:sqlite';
import { verifyStartupLabOffer, verifyStoredStartupLabPackage } from './verify-startup-ota-lab.mjs';

const baselineVersion = '0.3.0';
const candidateVersion = '0.3.1';
const sha256 = (value) => createHash('sha256').update(value).digest('hex');

const isEd25519PublicKey = (key) => key instanceof KeyObject && key.type === 'public' &&
    key.asymmetricKeyType === 'ed25519';
const fingerprint = (key) => sha256(key.export({ type: 'spki', format: 'der' }));

export function startupLabKeyAuthorization({ baselineSha256, profile, keyGeneration, publicKey }) {
    if (typeof baselineSha256 !== 'string' || !/^[0-9a-f]{64}$/u.test(baselineSha256) ||
        typeof profile !== 'string' || !/^[a-z0-9.-]{1,80}$/u.test(profile) ||
        !Number.isSafeInteger(keyGeneration) || keyGeneration <= 0 || !isEd25519PublicKey(publicKey)) {
        throw new Error('Invalid Startup key authorization target.');
    }
    return Buffer.from(JSON.stringify({
        schema: 'openjibo.startup-lab.key-authorization.v1',
        baselineSha256,
        profile,
        keyGeneration,
        keyFingerprint: fingerprint(publicKey)
    }), 'utf8');
}

// The local operator pins a separate authorization key during bootstrap.
export function openStartupLabStore({ databasePath, baselinePackage, baselineSha256, publicKey,
    keyGeneration = 0, profile, authorityKey, authorizationSignature }) {
    if (!Buffer.isBuffer(baselinePackage) || !baselinePackage.length || baselinePackage.length > 4 * 1024 * 1024 ||
        sha256(baselinePackage) !== baselineSha256) {
        throw new Error('Startup baseline does not match its trusted pin.');
    }
    if (!isEd25519PublicKey(publicKey) || !Number.isSafeInteger(keyGeneration) || keyGeneration < 0 ||
        (authorityKey !== undefined && !isEd25519PublicKey(authorityKey))) {
        throw new Error('Invalid Startup signing trust configuration.');
    }
    const keyFingerprint = fingerprint(publicKey);
    const authorityFingerprint = authorityKey ? fingerprint(authorityKey) : null;
    if (authorityFingerprint === keyFingerprint) {
        throw new Error('Startup key authorization requires a separate authority key.');
    }
    if (keyGeneration > 0 && (!authorityKey || !Buffer.isBuffer(authorizationSignature) ||
        authorizationSignature.length !== 64 || !verify(null,
            startupLabKeyAuthorization({ baselineSha256, profile, keyGeneration, publicKey }),
            authorityKey, authorizationSignature))) {
        throw new Error('Startup release key authorization is invalid.');
    }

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
                CREATE TABLE IF NOT EXISTS startup_lab_authority (
                    id INTEGER PRIMARY KEY CHECK (id = 1),
                    fingerprint TEXT NOT NULL,
                    profile TEXT NOT NULL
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
            const authority = db.prepare('SELECT fingerprint, profile FROM startup_lab_authority WHERE id = 1').get();
            if (authority) {
                if (authority.fingerprint !== authorityFingerprint || authority.profile !== profile)
                    throw new Error('Startup authorization authority or profile differs from the local pin.');
            } else if (keyGeneration > 0) {
                throw new Error('The Startup authorization authority must be pinned before rotating.');
            } else if (authorityFingerprint) {
                if (typeof profile !== 'string' || !/^[a-z0-9.-]{1,80}$/u.test(profile))
                    throw new Error('Invalid Startup authorization profile.');
                db.prepare('INSERT INTO startup_lab_authority (id, fingerprint, profile) VALUES (1, ?, ?)')
                    .run(authorityFingerprint, profile);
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
    const readTrust = db.prepare(`
        SELECT trust.generation, trust.fingerprint, authority.fingerprint AS authority, authority.profile
        FROM startup_lab_trust trust LEFT JOIN startup_lab_authority authority USING (id) WHERE trust.id = 1
    `);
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
            if (stored?.generation !== keyGeneration || stored.fingerprint !== keyFingerprint ||
                stored.authority !== authorityFingerprint || (authorityFingerprint && stored.profile !== profile))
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

    function withSelectedPackage(action) {
        return withCurrentTrust((state) => {
            const active = state.phase === 'booting' || state.phase === 'confirmed';
            const bytes = active ? verifiedCandidate(state) : Buffer.from(state.baseline);
            if (!bytes || (!active && sha256(bytes) !== baselineSha256)) {
                throw new Error('The selected Startup package failed its integrity check.');
            }
            return action({ version: active ? candidateVersion : baselineVersion, bytes });
        });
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
            return withSelectedPackage((selected) => selected);
        },

        withSelectedPackage,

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
