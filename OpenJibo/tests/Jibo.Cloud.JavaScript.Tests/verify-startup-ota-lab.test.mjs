import assert from 'node:assert/strict';
import { execFileSync, spawn, spawnSync } from 'node:child_process';
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { EventEmitter, once } from 'node:events';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';
import test from 'node:test';
import { verifyStartupLabOffer } from '../../scripts/bootstrap/verify-startup-ota-lab.mjs';
import healthObserver from '../../robot/startup-launcher/ssm-startup-health-observer.js';
import { selectStartup, systemManager } from './openjibo-ssm.fixture.mjs';

const { publicKey, privateKey } = generateKeyPairSync('ed25519');
const otherKey = generateKeyPairSync('ed25519').publicKey;
const packageBytes = Buffer.from('offline candidate package fixture');
const nowMs = 1_800_000_000_000;

function request(offerChanges, requestChanges) {
    const metadata = Buffer.from(JSON.stringify({
        schema: 'openjibo.startup-ota-lab-offer.v1',
        channel: 'lab',
        profile: 'ssm-3.8.3-int-developer',
        component: 'openjibo-startup',
        fromVersion: '0.3.0',
        toVersion: '0.3.1',
        sequence: 3,
        expiresAtMs: nowMs + 1000,
        sizeBytes: packageBytes.length,
        sha256: createHash('sha256').update(packageBytes).digest('hex'),
        ...offerChanges,
    }));
    return {
        metadata, signature: sign(null, metadata, privateKey), packageBytes, publicKey,
        optedIn: true, converted: true, profile: 'ssm-3.8.3-int-developer',
        installedVersion: '0.3.0', confirmedSequence: 2, nowMs, ...requestChanges,
    };
}

test('accepts the exact signed lab offer and package for the expected baseline', () => {
    assert.deepEqual(verifyStartupLabOffer(request()), { accepted: true, sequence: 3, version: '0.3.1' });
});

test('requires opt-in, conversion, profile, and installed version', () => {
    for (const device of [{ optedIn: false }, { converted: false },
        { profile: 'unknown' }, { installedVersion: '0.3.1' }]) {
        assert.equal(verifyStartupLabOffer(request({}, device)).reason, 'ineligible');
    }
});

test('rejects offer tampering and signatures from an untrusted key', () => {
    const input = request();
    input.metadata = Buffer.concat([input.metadata, Buffer.from(' ')]);
    assert.equal(verifyStartupLabOffer(input).reason, 'unverified-metadata');
    assert.equal(verifyStartupLabOffer(request({}, { publicKey: otherKey })).reason, 'unverified-metadata');
    assert.equal(verifyStartupLabOffer(request({}, { publicKey: privateKey })).reason, 'invalid-trust-input');
});

test('rejects signed metadata with the wrong target or freshness', () => {
    for (const offer of [{ channel: 'stable' }, { fromVersion: '0.2.0' },
        { toVersion: '0.3.0' }, { profile: 'another-profile' }]) {
        assert.equal(verifyStartupLabOffer(request(offer)).reason, 'wrong-target');
    }
    assert.equal(verifyStartupLabOffer(request({ expiresAtMs: nowMs })).reason, 'expired-or-stale');
    assert.equal(verifyStartupLabOffer(request({}, { confirmedSequence: 3 })).reason, 'expired-or-stale');
});

test('rejects malformed metadata and both missing and modified package bytes', () => {
    assert.equal(verifyStartupLabOffer(request({ sequence: '3' })).reason, 'invalid-metadata');
    assert.equal(verifyStartupLabOffer(request({ extra: true })).reason, 'invalid-metadata');
    const modified = Buffer.from(packageBytes);
    modified[0] ^= 1;
    for (const bytes of [undefined, packageBytes.subarray(0, 4), modified]) {
        assert.equal(verifyStartupLabOffer(request({}, { packageBytes: bytes })).reason, 'package-mismatch');
    }
});

test('refuses signed duplicate fields including escaped aliases', () => {
    for (const member of ['"sequence":1', '"sequenc\\u0065":1', '"channel":{"ignored":"lab"}']) {
        const input = request();
        input.metadata = Buffer.from('{' + member + ',' + input.metadata.toString().slice(1));
        input.signature = sign(null, input.metadata, privateKey);
        assert.equal(verifyStartupLabOffer(input).reason, 'invalid-metadata');
    }
});

function buildFixture() {
    const builder = fileURLToPath(new URL('../../scripts/bootstrap/build-startup-ota-lab.py', import.meta.url));
    const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
    const generated = JSON.parse(execFileSync(python, ['-B', '-c', `
import base64, io, json, runpy, sys, zipfile
builder = runpy.run_path(sys.argv[1])
bundle = builder["build"](builder["ROOT"])
assert bundle == builder["build"](builder["ROOT"]), "OTA bundle is not reproducible"
with zipfile.ZipFile(io.BytesIO(bundle)) as archive:
    inventory = json.loads(archive.read("lab-inventory.json"))
    baseline, candidate = inventory["releases"]
    print(json.dumps({
        "baseline": base64.b64encode(archive.read(baseline["file"])).decode(),
        "candidate": base64.b64encode(archive.read(candidate["file"])).decode(),
        "sha256": candidate["sha256"],
        "sizeBytes": candidate["sizeBytes"],
    }))
`, builder], { encoding: 'utf8', maxBuffer: 16 * 1024 * 1024 }));
    const candidate = Buffer.from(generated.candidate, 'base64');
    const baseline = Buffer.from(generated.baseline, 'base64');
    const offer = { sha256: generated.sha256, sizeBytes: generated.sizeBytes };
    return { candidate, baseline, offer };
}

test('verifies the actual reproducible candidate and rejects the baseline and a partial download', () => {
    const { candidate, baseline, offer } = buildFixture();
    const signed = request(offer, { packageBytes: candidate });
    assert.deepEqual(verifyStartupLabOffer(signed), { accepted: true, sequence: 3, version: '0.3.1' });
    assert.equal(verifyStartupLabOffer({ ...signed, packageBytes: baseline }).reason, 'package-mismatch');
    assert.equal(verifyStartupLabOffer({ ...signed, packageBytes: candidate.subarray(0, -1) }).reason,
        'package-mismatch');
    assert.equal(verifyStartupLabOffer(signed).accepted, true);
});

test('binds an unsigned lab ZIP to committed source bytes and rejects changed bytes', (t) => {
    const sourceRoot = fileURLToPath(new URL('../../../', import.meta.url));
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-startup-source-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
    const builder = 'OpenJibo/scripts/bootstrap/build-startup-ota-lab.py';
    const skill = 'OpenJibo/robot/skills/openjibo-startup';
    const files = ['LICENSE', builder, ...['index.html', 'openjibo-hero.png', 'package.json', 'startup.js']
        .map(name => `${skill}/${name}`)];
    for (const name of files) {
        const destination = join(root, name);
        mkdirSync(dirname(destination), { recursive: true });
        if (name === builder) {
            writeFileSync(destination, readFileSync(join(sourceRoot, name), 'utf8').replaceAll('\r\n', '\n'));
        } else {
            cpSync(join(sourceRoot, name), destination);
        }
    }
    // The fixture initializes and commits a separate repository even when the
    // caller passes Git worktree paths through the environment.
    const fixtureEnv = { ...process.env };
    const localGitVariables = execFileSync('git', ['rev-parse', '--local-env-vars'], { encoding: 'utf8' });
    for (const name of localGitVariables.trim().split(/\s+/)) delete fixtureEnv[name];
    const git = (...args) => execFileSync('git', ['-C', root, '-c', 'core.autocrlf=false', ...args],
        { encoding: 'utf8', env: fixtureEnv }).trim();
    git('init', '--quiet');
    git('add', '--', ...files);
    git('-c', 'user.name=Startup fixture', '-c', 'user.email=fixture@example.invalid',
        '-c', 'commit.gpgsign=false', 'commit', '--quiet', '-m', 'Pin synthetic Startup build inputs');
    const revision = git('rev-parse', 'HEAD');
    const bundle = join(root, 'lab.zip');
    const cli = (...args) => spawnSync(python, ['-B', join(root, builder), ...args],
        { encoding: 'utf8', env: fixtureEnv });
    assert.equal(cli(bundle).status, 0);
    const original = readFileSync(bundle);
    writeFileSync(join(root, skill, 'startup.js'), 'dirty working-tree input');
    const verified = cli(bundle, '--verify-source', revision);
    assert.equal(verified.status, 0, verified.stderr);
    const receipt = JSON.parse(verified.stdout);
    assert.equal(receipt.sourceRevision, revision);
    assert.equal(receipt.bundleSha256, createHash('sha256').update(original).digest('hex'));
    assert.deepEqual(Object.keys(receipt.sourceFiles).sort(), files.sort());
    assert.equal(receipt.releaseSignaturesPresent, false);
    assert.deepEqual(readFileSync(bundle), original);

    const prepared = join(root, 'unsigned-offer');
    const now = Date.now();
    const expiry = String(now + 60 * 60 * 1000);
    const exportOffer = (output, sequence, expires) =>
        cli(bundle, '--verify-source', revision, '--prepare-offer', output,
            '--sequence', sequence, '--expires-at-ms', expires);
    const preparedResult = exportOffer(prepared, '7', expiry);
    assert.equal(preparedResult.status, 0, preparedResult.stderr);
    const signingRequest = JSON.parse(readFileSync(join(prepared, 'signing-request.json')));
    assert.deepEqual(signingRequest.sourceVerification, receipt);
    assert.equal(signingRequest.readyToDistribute, false);
    const metadata = readFileSync(join(prepared, signingRequest.unsignedOfferFile));
    assert.equal(signingRequest.unsignedOfferSha256, createHash('sha256').update(metadata).digest('hex'));
    const candidate = readFileSync(join(prepared, signingRequest.candidateFile));
    assert.equal(signingRequest.candidateSha256, createHash('sha256').update(candidate).digest('hex'));
    const signed = { ...request({}, { nowMs: now }), metadata, packageBytes: candidate,
        signature: sign(null, metadata, privateKey) };
    assert.deepEqual(verifyStartupLabOffer(signed), { accepted: true, sequence: 7, version: '0.3.1' });
    assert.equal(verifyStartupLabOffer({ ...signed, signature: undefined }).reason, 'unverified-metadata');
    assert.equal(exportOffer(prepared, '7', expiry).status, 2);
    const invalid = join(root, 'invalid-offer');
    assert.equal(exportOffer(invalid, '9007199254740992', expiry).status, 2);
    assert.equal(exportOffer(invalid, '7', String(now - 1000)).status, 2);
    writeFileSync(bundle, Buffer.concat([original, Buffer.from([0])]));
    assert.match(cli(bundle, '--verify-source', revision).stderr, /differs from the pinned Git source/);
    assert.match(exportOffer(invalid, '7', expiry).stderr, /differs from the pinned Git source/);
    assert.match(cli(bundle, '--verify-source', 'HEAD').stderr, /full Git commit ID/);
    assert.equal(existsSync(invalid), false);

    git('restore', '--', `${skill}/startup.js`);
    const oversizedArt = `${skill}/openjibo-hero.png`;
    writeFileSync(join(root, oversizedArt), Buffer.alloc(4 * 1024 * 1024));
    git('add', '--', oversizedArt);
    git('-c', 'user.name=Startup fixture', '-c', 'user.email=fixture@example.invalid',
        '-c', 'commit.gpgsign=false', 'commit', '--quiet', '-m', 'Use oversized candidate fixture');
    const oversizedBundle = join(root, 'oversized.zip');
    assert.equal(cli(oversizedBundle).status, 0);
    const oversizedOffer = cli(oversizedBundle, '--verify-source', git('rev-parse', 'HEAD'),
        '--prepare-offer', invalid, '--sequence', '7', '--expires-at-ms', expiry);
    assert.equal(oversizedOffer.status, 2);
    assert.match(oversizedOffer.stderr, /package limit/);
    assert.equal(existsSync(invalid), false);
});

test('a competing preparation reuses only byte-identical installed files', (t) => {
    const { candidate } = buildFixture();
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-startup-prepare-race-'));
    t.after(() => rmSync(root, { recursive: true, force: true }));
    const materializer = fileURLToPath(new URL('../../scripts/bootstrap/materialize-startup-ota-lab.py', import.meta.url));
    const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
    const receipt = JSON.parse(execFileSync(python, ['-B', '-c', `
import json
from pathlib import Path
import runpy
from shutil import copytree
import sys
from unittest.mock import patch

module = runpy.run_path(sys.argv[1])
materialize = module["materialize"]
root = Path(sys.argv[2])
package = sys.stdin.buffer.read()
rename = Path.rename

for case in ("identical", "different"):
    trial = root / case
    trial.mkdir()
    collisions = []

    def competing_rename(source, target):
        copytree(source, target)
        if case == "different":
            (target / "startup.js").write_bytes(b"unexpected bytes")
        collisions.append(target)
        return rename(source, target)

    with patch.object(Path, "rename", competing_rename):
        if case == "identical":
            receipt = materialize(trial, "0.3.1", package)
        else:
            try:
                materialize(trial, "0.3.1", package)
            except module["InstalledStartupMismatch"]:
                pass
            else:
                raise AssertionError("accepted different installed bytes")
    assert len(collisions) == 1
    assert not (trial / "selected.json").exists()
    assert list((trial / "releases").iterdir()) == collisions

print(json.dumps(receipt))
`, materializer, root], { input: candidate, encoding: 'utf8' }));
    assert.equal(receipt.version, '0.3.1');
    assert.equal(receipt.packageSha256, createHash('sha256').update(candidate).digest('hex'));
});

test('refuses a different or missing profile before opening the retained lab state', async (t) => {
    const { openStartupLabStore } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const directory = mkdtempSync(join(tmpdir(), 'openjibo-startup-profile-'));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    const baseline = Buffer.from('offline baseline package fixture');
    const options = {
        databasePath: join(directory, 'trial.sqlite'),
        baselinePackage: baseline,
        baselineSha256: createHash('sha256').update(baseline).digest('hex'),
        publicKey,
        profile: 'ssm-3.8.3-int-developer'
    };
    const conditions = { optedIn: true, converted: true, nowMs };

    function expectProfileRefusal(profile) {
        assert.throws(() => {
            const store = openStartupLabStore({ ...options, profile });
            store.close();
        }, /Unsupported Startup OTA lab profile/u);
    }

    expectProfileRefusal('ssm-other');
    assert.equal(existsSync(options.databasePath), false);

    let store = openStartupLabStore(options);
    let trial;
    try {
        assert.equal(store.stage(request(), conditions).accepted, true);
        trial = store.beginBoot(conditions);
        assert.equal(trial.trialStarted, true);
    } finally {
        store.close();
    }
    const bootingBytes = readFileSync(options.databasePath);
    expectProfileRefusal('ssm-other');
    expectProfileRefusal(undefined);
    assert.deepEqual(readFileSync(options.databasePath), bootingBytes);

    store = openStartupLabStore(options);
    try {
        assert.deepEqual(store.selectedPackage(), { version: '0.3.1', bytes: packageBytes });
        assert.deepEqual(store.finishBoot(trial.bootId, true), { accepted: true, confirmedSequence: 3 });
    } finally {
        store.close();
    }
    const confirmedBytes = readFileSync(options.databasePath);
    expectProfileRefusal('ssm-other');
    assert.deepEqual(readFileSync(options.databasePath), confirmedBytes);

    store = openStartupLabStore(options);
    try {
        assert.deepEqual(store.beginBoot({ ...conditions, nowMs: nowMs + 2000 }),
            { trialStarted: false, reason: 'confirmed-release' });
        assert.deepEqual(store.selectedPackage(), { version: '0.3.1', bytes: packageBytes });
    } finally {
        store.close();
    }
});

test('persists Startup recovery and rejects attempted or confirmed offers across reopen', async (t) => {
    const { DatabaseSync } = await import('node:sqlite');
    const { openStartupLabStore } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const directory = mkdtempSync(join(tmpdir(), 'openjibo-startup-ota-'));
    const options = {
        databasePath: join(directory, 'trial.sqlite'),
        baselinePackage: baseline,
        baselineSha256: createHash('sha256').update(baseline).digest('hex'),
        publicKey,
        profile: 'ssm-3.8.3-int-developer'
    };
    const conditions = { optedIn: true, converted: true, nowMs };
    const signed = (sequence) => request({ ...offer, sequence }, { packageBytes: candidate });
    let store = openStartupLabStore(options);
    t.after(() => {
        store.close();
        rmSync(directory, { recursive: true, force: true });
    });
    assert.equal(store.stage(signed(3), conditions).accepted, true);
    assert.deepEqual(store.selectedPackage(), { bytes: baseline, version: '0.3.0' });
    const rootlessStore = store;
    options.authorityKey = generateKeyPairSync('ed25519').publicKey;
    try {
        store = openStartupLabStore(options);
        assert.throws(() => rootlessStore.selectedPackage(), /signing trust changed/u);
    } finally {
        rootlessStore.close();
    }
    const launched = store.beginBoot(conditions);
    assert.equal(launched.trialStarted, true);
    assert.deepEqual(store.selectedPackage(), { bytes: candidate, version: '0.3.1' });
    const fixtureDatabase = new DatabaseSync(options.databasePath);
    try {
        const replaceBaseline = fixtureDatabase.prepare('UPDATE startup_lab SET baseline = ? WHERE id = 1');
        replaceBaseline.run(Buffer.from('damaged offline baseline'));
        assert.throws(() => store.beginBoot(conditions), /baseline differs from the trusted pin/);
        assert.throws(() => store.finishBoot(launched.bootId, false), /baseline differs from the trusted pin/);
        assert.throws(() => store.withdrawStagedOffer(), /baseline differs from the trusted pin/);
        assert.deepEqual(store.selectedPackage(), { bytes: candidate, version: '0.3.1' });
        replaceBaseline.run(baseline);
    } finally {
        fixtureDatabase.close();
    }
    store.close();
    // Model a store written before the trust table existed.
    const legacy = new DatabaseSync(options.databasePath);
    try {
        legacy.exec('DROP TABLE startup_lab_trust');
    } finally {
        legacy.close();
    }
    store = openStartupLabStore(options);
    assert.deepEqual(store.selectedPackage(), { bytes: candidate, version: '0.3.1' });
    assert.equal(store.beginBoot(conditions).reason, 'unconfirmed-boot-restored');
    assert.deepEqual(store.selectedPackage(), { bytes: baseline, version: '0.3.0' });
    assert.equal(store.finishBoot(launched.bootId, true).reason, 'boot-observation-mismatch');

    assert.equal(store.stage(signed(3), conditions).reason, 'expired-or-stale');
    assert.equal(store.stage(signed(4), conditions).accepted, true);
    const unhealthy = store.beginBoot(conditions);
    assert.deepEqual(store.finishBoot(unhealthy.bootId, false), { accepted: true, baselineRestored: true });
    store.close();
    store = openStartupLabStore(options);
    assert.equal(store.stage(signed(4), conditions).reason, 'expired-or-stale');
    assert.equal(store.stage(signed(5), conditions).accepted, true);
    const retry = store.beginBoot(conditions);
    assert.equal(store.finishBoot(unhealthy.bootId, true).reason, 'boot-observation-mismatch');
    assert.deepEqual(store.finishBoot(retry.bootId, true), { accepted: true, confirmedSequence: 5 });
    store.close();
    store = openStartupLabStore(options);
    assert.deepEqual(store.selectedPackage(), { bytes: candidate, version: '0.3.1' });
    assert.deepEqual(store.restoreBaseline(), { baselineRestored: true, confirmedSequence: 5 });
    assert.equal(store.stage(signed(5), conditions).reason, 'expired-or-stale');

    const next = signed(6);
    assert.equal(store.stage(next, conditions).accepted, true);
    const stagedFault = new DatabaseSync(options.databasePath);
    try {
        const replaceBaseline = stagedFault.prepare('UPDATE startup_lab SET baseline = ? WHERE id = 1');
        replaceBaseline.run(Buffer.from('damaged offline baseline'));
        assert.throws(() => store.beginBoot({ ...conditions, optedIn: false }), /baseline differs from the trusted pin/);
        assert.equal(stagedFault.prepare('SELECT phase FROM startup_lab WHERE id = 1').get().phase, 'staged');
        replaceBaseline.run(baseline);
    } finally {
        stagedFault.close();
    }
    assert.equal(store.beginBoot({ ...conditions, nowMs: nowMs + 1000 }).reason, 'expired-or-stale');
    store.close();
    store = openStartupLabStore(options);
    assert.deepEqual(store.selectedPackage(), { bytes: baseline, version: '0.3.0' });
    assert.equal(store.stage(next, conditions).reason, 'expired-or-stale');
    const optedOut = signed(7);
    assert.equal(store.stage(optedOut, conditions).accepted, true);
    assert.equal(store.beginBoot({ ...conditions, optedIn: false }).reason, 'ineligible');
    assert.equal(store.stage(optedOut, conditions).reason, 'expired-or-stale');
    const explicitlyWithdrawn = signed(8);
    assert.equal(store.stage(explicitlyWithdrawn, conditions).accepted, true);
    assert.deepEqual(store.withdrawStagedOffer(), { stagedOfferWithdrawn: true });
    assert.equal(store.beginBoot(conditions).reason, 'no-staged-trial');
    assert.deepEqual(store.selectedPackage(), { bytes: baseline, version: '0.3.0' });
    store.close();
    store = openStartupLabStore(options);
    assert.equal(store.stage(explicitlyWithdrawn, conditions).reason, 'expired-or-stale');
    const later = signed(9);
    assert.equal(store.stage(later, conditions).accepted, true);
    const pending = store.beginBoot(conditions);
    assert.equal(pending.trialStarted, true);
    assert.deepEqual(store.withdrawStagedOffer(), { stagedOfferWithdrawn: true, baselineRestored: true });
    assert.equal(store.finishBoot(pending.bootId, true).reason, 'boot-observation-mismatch');
    store.close();
    store = openStartupLabStore(options);
    assert.deepEqual(store.selectedPackage(), { bytes: baseline, version: '0.3.0' });
    assert.equal(store.stage(later, conditions).reason, 'expired-or-stale');
    assert.equal(store.stage(signed(10), conditions).accepted, true);
    const abandoned = store.beginBoot(conditions);
    assert.equal(abandoned.trialStarted, true);
    assert.deepEqual(store.restoreBaseline(), { baselineRestored: true, confirmedSequence: 5 });
    assert.equal(store.stage(signed(10), conditions).reason, 'expired-or-stale');

    const staged = signed(11);
    assert.equal(store.stage(staged, conditions).accepted, true);
    assert.deepEqual(store.restoreBaseline(), { baselineRestored: true, confirmedSequence: 5 });
    store.close();
    store = openStartupLabStore(options);
    assert.equal(store.beginBoot(conditions).reason, 'no-staged-trial');
    assert.deepEqual(store.selectedPackage(), { bytes: baseline, version: '0.3.0' });
    assert.equal(store.stage(staged, conditions).reason, 'expired-or-stale');
    assert.equal(store.stage(signed(12), conditions).accepted, true);
});

test('installs the verified Startup files and restores the active selection after failure', async (t) => {
    const { openStartupLabStore } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { startupLabInstaller } = await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-startup-install-'));
    const options = {
        databasePath: join(root, 'trial.sqlite'), baselinePackage: baseline,
        baselineSha256: createHash('sha256').update(baseline).digest('hex'),
        publicKey, profile: 'ssm-3.8.3-int-developer'
    };
    const sentinel = join(root, 'unrelated.txt');
    writeFileSync(sentinel, 'preserve this file');
    const conditions = { optedIn: true, converted: true, nowMs };
    let store = openStartupLabStore(options);
    let installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    t.after(() => {
        store.close();
        rmSync(root, { recursive: true, force: true });
    });

    function active() {
        return JSON.parse(readFileSync(join(root, 'selected.json'), 'utf8'));
    }
    function html() {
        return readFileSync(join(root, active().relativeDirectory, 'index.html'), 'utf8');
    }

    const initial = installer.beginBoot(conditions).installation;
    const originalHtml = html();
    assert.equal(initial.version, '0.3.0');
    assert.doesNotMatch(originalHtml, /OTA lab candidate/u);

    const incomplete = candidate.subarray(0, -30);
    const malformedOffer = request({
        sha256: createHash('sha256').update(incomplete).digest('hex'),
        sizeBytes: incomplete.length
    }, { packageBytes: incomplete });
    assert.equal(store.stage(malformedOffer, conditions).accepted, true);
    assert.equal(installer.beginBoot(conditions).reason, 'candidate-install-failed');
    assert.deepEqual(active(), initial);
    assert.equal(store.stage(malformedOffer, conditions).reason, 'expired-or-stale');

    const signed = request({ ...offer, sequence: 4 }, { packageBytes: candidate });
    assert.equal(store.stage(signed, conditions).accepted, true);
    const boot = installer.beginBoot(conditions);
    assert.equal(boot.trialStarted, true);
    assert.match(html(), /OTA lab candidate 0\.3\.1/u);
    store.close();
    store = openStartupLabStore(options);
    installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    assert.equal(installer.beginBoot(conditions).reason, 'unconfirmed-boot-restored');
    assert.deepEqual(active(), initial);
    assert.equal(html(), originalHtml);

    assert.equal(store.stage(signed, conditions).reason, 'expired-or-stale');
    const retryOffer = request({ ...offer, sequence: 5 }, { packageBytes: candidate });
    assert.equal(store.stage(retryOffer, conditions).accepted, true);
    const retried = installer.beginBoot(conditions);
    assert.deepEqual(installer.finishBoot(retried.bootId, true), { accepted: true, confirmedSequence: 5 });
    assert.equal(active().version, '0.3.1');
    assert.equal(installer.restoreBaseline().confirmedSequence, 5);
    assert.equal(store.stage(retryOffer, conditions).reason, 'expired-or-stale');
    const driftOffer = request({ ...offer, sequence: 6 }, { packageBytes: candidate });
    assert.equal(store.stage(driftOffer, conditions).accepted, true);
    const drifted = installer.beginBoot(conditions);
    writeFileSync(join(root, active().relativeDirectory, 'index.html'), 'modified fixture');
    assert.equal(installer.finishBoot(drifted.bootId, true).reason, 'installation-mismatch');
    assert.equal(store.stage(driftOffer, conditions).reason, 'expired-or-stale');
    assert.deepEqual(active(), initial);
    assert.equal(html(), originalHtml);
    assert.equal(readFileSync(sentinel, 'utf8'), 'preserve this file');
});

test('preserves and verifies the baseline after a partial candidate write runs out of storage', async (t) => {
    const { openStartupLabStore } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { startupLabInstaller } = await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-ota-full-storage-'));
    const baselineSha256 = createHash('sha256').update(baseline).digest('hex');
    const options = {
        databasePath: join(root, 'trial.sqlite'), baselinePackage: baseline,
        baselineSha256, publicKey, profile: 'ssm-3.8.3-int-developer'
    };
    const conditions = { optedIn: true, converted: true, nowMs };
    let store = openStartupLabStore(options);
    t.after(() => {
        store?.close();
        rmSync(root, { recursive: true, force: true });
    });
    let installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    const initial = installer.beginBoot(conditions).installation;
    assert.equal(initial.packageSha256, baselineSha256);

    const hook = join(root, 'python-fixture');
    mkdirSync(hook);
    writeFileSync(join(hook, 'sitecustomize.py'), `
import errno
import os
import sys

# Fail inside the real materializer after one candidate file has synced.
if len(sys.argv) == 4 and sys.argv[1] == "prepare" and sys.argv[3] == "0.3.1":
    original_fsync = os.fsync
    calls = 0

    def fsync_with_full_storage(fd):
        global calls
        calls += 1
        if calls == 2:
            raise OSError(errno.ENOSPC, "detached test storage exhausted")
        original_fsync(fd)

    os.fsync = fsync_with_full_storage
`);
    const signed = request({ ...offer, sequence: 3 }, { packageBytes: candidate });
    assert.equal(store.stage(signed, conditions).accepted, true);
    const previousPythonPath = process.env.PYTHONPATH;
    let failure;
    try {
        process.env.PYTHONPATH = hook;
        failure = installer.beginBoot(conditions);
    } finally {
        if (previousPythonPath === undefined) delete process.env.PYTHONPATH;
        else process.env.PYTHONPATH = previousPythonPath;
    }
    assert.deepEqual(failure, {
        trialStarted: false, reason: 'candidate-storage-exhausted',
        baselineRestored: true, installation: initial
    });
    assert.deepEqual(readdirSync(join(root, 'releases')), [baselineSha256]);
    assert.deepEqual(installer.verifySelection(), initial);

    store.close();
    store = null;
    store = openStartupLabStore(options);
    installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    assert.deepEqual(installer.beginBoot(conditions).installation, initial);
    assert.equal(store.stage(signed, conditions).reason, 'expired-or-stale');
    const newer = request({ ...offer, sequence: 4 }, { packageBytes: candidate });
    assert.equal(store.stage(newer, conditions).accepted, true);
    const boot = installer.beginBoot(conditions);
    assert.equal(boot.trialStarted, true);
    assert.deepEqual(installer.finishBoot(boot.bootId, true), { accepted: true, confirmedSequence: 4 });
});

test('recovers after the boot process is killed before it can report health', async (t) => {
    const { openStartupLabStore } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { startupLabInstaller } = await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-killed-ota-'));
    const options = {
        databasePath: join(root, 'trial.sqlite'), baselinePackage: baseline,
        baselineSha256: createHash('sha256').update(baseline).digest('hex'),
        publicKey, profile: 'ssm-3.8.3-int-developer'
    };
    const conditions = { optedIn: true, converted: true, nowMs };
    const signed = request(offer, { packageBytes: candidate });
    let store = openStartupLabStore(options);
    t.after(() => {
        store?.close();
        rmSync(root, { recursive: true, force: true });
    });
    const initial = startupLabInstaller({ store, root, python: process.env.PYTHON }).beginBoot(conditions).installation;
    assert.equal(store.stage(signed, conditions).accepted, true);
    store.close();
    store = null;
    writeFileSync(join(root, 'baseline.zip'), baseline);
    writeFileSync(join(root, 'public.pem'), publicKey.export({ type: 'spki', format: 'pem' }));

    const bootstrap = new URL('../../scripts/bootstrap/', import.meta.url);
    const child = spawn(process.execPath, ['--input-type=module', '--eval', `
        import { createPublicKey } from 'node:crypto';
        import { readFileSync } from 'node:fs';
        import { join } from 'node:path';
        import { openStartupLabStore } from ${JSON.stringify(new URL('startup-ota-lab-store.mjs', bootstrap).href)};
        import { startupLabInstaller } from ${JSON.stringify(new URL('startup-ota-lab-installer.mjs', bootstrap).href)};
        const [root, baselineSha256, now] = process.argv.slice(1);
        const store = openStartupLabStore({
            databasePath: join(root, 'trial.sqlite'), baselinePackage: readFileSync(join(root, 'baseline.zip')),
            baselineSha256, publicKey: createPublicKey(readFileSync(join(root, 'public.pem'))),
            profile: 'ssm-3.8.3-int-developer'
        });
        const installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
        process.send(installer.beginBoot({ optedIn: true, converted: true, nowMs: Number(now) }));
        // Wait for the parent without confirming health or closing SQLite.
        setInterval(() => {}, 60000);
    `, root, options.baselineSha256, String(nowMs)], { stdio: ['ignore', 'ignore', 'inherit', 'ipc'] });
    const exited = once(child, 'exit');
    let boot;
    try {
        [boot] = await Promise.race([
            once(child, 'message', { signal: AbortSignal.timeout(15000) }),
            exited.then(() => { throw new Error('Boot process exited before selecting the candidate.'); })
        ]);
        assert.equal(boot.trialStarted, true);
        assert.equal(JSON.parse(readFileSync(join(root, 'selected.json'), 'utf8')).version, '0.3.1');
        assert.equal(child.kill('SIGKILL'), true);
        assert.deepEqual(await exited, [null, 'SIGKILL']);
    } finally {
        if (child.exitCode === null && child.signalCode === null) child.kill('SIGKILL');
        await exited.catch(() => {});
    }

    store = openStartupLabStore(options);
    const recovered = startupLabInstaller({ store, root, python: process.env.PYTHON }).beginBoot(conditions);
    assert.equal(recovered.reason, 'unconfirmed-boot-restored');
    assert.deepEqual(recovered.installation, initial);
    assert.deepEqual(JSON.parse(readFileSync(join(root, 'selected.json'), 'utf8')), initial);
    assert.equal(store.finishBoot(boot.bootId, true).reason, 'boot-observation-mismatch');
    assert.equal(store.stage(signed, conditions).reason, 'expired-or-stale');
});

test('restores the baseline when confirmed Startup files drift before a later boot', async (t) => {
    const { openStartupLabStore } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { startupLabInstaller } = await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-confirmed-ota-'));
    const options = {
        databasePath: join(root, 'trial.sqlite'), baselinePackage: baseline,
        baselineSha256: createHash('sha256').update(baseline).digest('hex'),
        publicKey, profile: 'ssm-3.8.3-int-developer'
    };
    const conditions = { optedIn: true, converted: true, nowMs };
    const signed = request({ ...offer, sequence: 4 }, { packageBytes: candidate });
    let store = openStartupLabStore(options);
    t.after(() => {
        store.close();
        rmSync(root, { recursive: true, force: true });
    });
    let installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    const initial = installer.beginBoot(conditions).installation;
    assert.equal(store.stage(signed, conditions).accepted, true);
    const boot = installer.beginBoot(conditions);
    assert.equal(installer.finishBoot(boot.bootId, true).confirmedSequence, 4);
    assert.equal(installer.beginBoot(conditions).installation.version, '0.3.1');

    const noPython = startupLabInstaller({ store, root, python: join(root, 'missing-python') });
    assert.throws(() => noPython.beginBoot(conditions), { code: 'ENOENT' });
    assert.equal(store.selectedPackage().version, '0.3.1');

    const suspectFile = join(root, boot.installation.relativeDirectory, 'index.html');
    const damaged = Buffer.alloc(4 * 1024 * 1024 + 1, 0x41);
    writeFileSync(suspectFile, damaged);
    store.close();
    store = openStartupLabStore(options);
    installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    assert.deepEqual(installer.beginBoot(conditions), {
        trialStarted: false, reason: 'confirmed-installation-mismatch', baselineRestored: true,
        confirmedSequence: 4, installation: initial
    });
    assert.deepEqual(JSON.parse(readFileSync(join(root, 'selected.json'), 'utf8')), initial);
    assert.deepEqual(readFileSync(suspectFile), damaged);
    store.close();
    store = openStartupLabStore(options);
    assert.equal(store.selectedPackage().version, '0.3.0');
    assert.equal(store.stage(signed, conditions).reason, 'expired-or-stale');
});

test('recovers from an incomplete staged record or a corrupt staged package across restart', async (t) => {
    const { DatabaseSync } = await import('node:sqlite');
    const { openStartupLabStore } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { startupLabInstaller } = await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    for (const [label, change, recordedSequence = 3] of [
        ['missing metadata', 'metadata = NULL'],
        ['corrupt package', "candidate = X'616263'"],
        ['corrupt signature', 'signature = zeroblob(64)'],
        ['mismatched recorded sequence', 'sequence = 2', 2],
    ]) {
        await t.test(label, (fixture) => {
            const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-staged-recovery-'));
            const options = {
                databasePath: join(root, 'trial.sqlite'), baselinePackage: baseline,
                baselineSha256: createHash('sha256').update(baseline).digest('hex'),
                publicKey, profile: 'ssm-3.8.3-int-developer'
            };
            const conditions = { optedIn: true, converted: true, nowMs };
            const signed = (sequence) => request({ ...offer, sequence }, { packageBytes: candidate });
            let store = openStartupLabStore(options);
            fixture.after(() => {
                store?.close();
                rmSync(root, { recursive: true, force: true });
            });
            assert.equal(store.stage(signed(3), conditions).accepted, true);
            store.close();
            store = null;
            const fault = new DatabaseSync(options.databasePath);
            try {
                fault.exec(`UPDATE startup_lab SET ${change} WHERE id = 1`);
            } finally {
                fault.close();
            }

            store = openStartupLabStore(options);
            const installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
            const boot = installer.beginBoot(conditions);
            assert.equal(boot.trialStarted, false);
            assert.equal(boot.baselineRestored, true);
            assert.equal(boot.reason, 'staged-record-mismatch');
            assert.equal(boot.installation.version, '0.3.0');
            assert.deepEqual(JSON.parse(readFileSync(join(root, 'selected.json'), 'utf8')), boot.installation);
            store.close();
            store = openStartupLabStore(options);
            assert.equal(store.stage(signed(recordedSequence), conditions).reason, 'expired-or-stale');
            assert.equal(store.stage(signed(4), conditions).accepted, true);
            assert.equal(store.beginBoot(conditions).trialStarted, true);
        });
    }
});

test('recovers after an OTA key change and rejects operations on stale handles', async (t) => {
    const { openStartupLabStore, startupLabKeyAuthorization } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { startupLabInstaller } = await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const replacement = generateKeyPairSync('ed25519');
    const authority = generateKeyPairSync('ed25519');
    const otherAuthority = generateKeyPairSync('ed25519');
    const conditions = { optedIn: true, converted: true, nowMs };
    const signed = (sequence, key = privateKey) => {
        const input = request({ ...offer, sequence }, { packageBytes: candidate });
        return { ...input, signature: sign(null, input.metadata, key) };
    };

    for (const phase of ['staged', 'booting', 'confirmed']) {
        await t.test(phase + ' package', (t) => {
            const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-lab-key-replacement-'));
            const options = {
                databasePath: join(root, 'trial.sqlite'),
                baselinePackage: baseline,
                baselineSha256: createHash('sha256').update(baseline).digest('hex'),
                publicKey, authorityKey: authority.publicKey, profile: 'ssm-3.8.3-int-developer',
            };
            let store = openStartupLabStore(options);
            let staleStore;
            t.after(() => {
                staleStore?.close();
                store?.close();
                rmSync(root, { recursive: true, force: true });
            });
            let installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
            const baselineInstall = installer.beginBoot(conditions).installation;
            assert.equal(store.stage(signed(3), conditions).accepted, true);
            let boot;
            if (phase !== 'staged') {
                boot = installer.beginBoot(conditions);
                assert.equal(boot.trialStarted, true);
                if (phase === 'confirmed')
                    assert.equal(installer.finishBoot(boot.bootId, true).confirmedSequence, 3);
            }

            assert.throws(() => openStartupLabStore({ ...options, publicKey: replacement.publicKey }),
                /stale or conflicting/u);
            assert.throws(() => openStartupLabStore({ ...options, keyGeneration: -1 }),
                /Invalid Startup signing trust configuration/u);
            const change = { ...options, publicKey: replacement.publicKey, keyGeneration: 1 };
            const delegation = startupLabKeyAuthorization(change);
            const authorized = { ...change, authorizationSignature: sign(null, delegation, authority.privateKey) };
            assert.throws(() => openStartupLabStore(change), /authorization is invalid/u);
            assert.throws(() => openStartupLabStore({
                ...change, authorizationSignature: sign(null, delegation, privateKey)
            }), /authorization is invalid/u);
            assert.throws(() => openStartupLabStore({
                ...change, authorityKey: otherAuthority.publicKey,
                authorizationSignature: sign(null, delegation, otherAuthority.privateKey)
            }), /differs from the local pin/u);
            assert.throws(() => openStartupLabStore({ ...authorized, profile: 'ssm-other' }),
                /authorization is invalid/u);
            assert.throws(() => openStartupLabStore({
                ...authorized, baselinePackage: candidate,
                baselineSha256: createHash('sha256').update(candidate).digest('hex')
            }), /authorization is invalid/u);
            assert.throws(() => openStartupLabStore({ ...authorized, keyGeneration: 2 }),
                /authorization is invalid/u);
            assert.throws(() => openStartupLabStore({ ...authorized, publicKey }),
                /authorization is invalid/u);
            assert.throws(() => openStartupLabStore({ ...authorized, databasePath: join(root, 'unconfigured.sqlite') }),
                /must be pinned before rotating/u);
            assert.throws(() => openStartupLabStore({ ...options, authorityKey: undefined }),
                /differs from the local pin/u);
            const nextStore = openStartupLabStore(authorized);
            staleStore = store;
            store = nextStore;
            assert.throws(() => openStartupLabStore(options), /stale or conflicting/u);
            assert.throws(() => staleStore.stage(signed(4), conditions), /signing trust changed/u);
            assert.throws(() => staleStore.selectedPackage(), /signing trust changed/u);
            assert.throws(() => staleStore.beginBoot(conditions), /signing trust changed/u);
            assert.throws(() => staleStore.withdrawStagedOffer(), /signing trust changed/u);
            assert.throws(() => staleStore.restoreBaseline(), /signing trust changed/u);
            if (boot) assert.throws(() => staleStore.finishBoot(boot.bootId, true), /signing trust changed/u);
            installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
            if (phase === 'confirmed')
                assert.throws(() => store.selectedPackage(), /failed its integrity check/u);
            const recovered = installer.beginBoot(conditions);
            assert.equal(recovered.trialStarted, false);
            assert.equal(recovered.reason, {
                staged: 'staged-record-mismatch',
                booting: 'unconfirmed-boot-restored',
                confirmed: 'confirmed-package-mismatch'
            }[phase]);
            assert.deepEqual(recovered.installation, baselineInstall);
            assert.equal(store.stage(signed(4), conditions).reason, 'unverified-metadata');
            assert.equal(store.stage(signed(3, replacement.privateKey), conditions).reason, 'expired-or-stale');
            assert.equal(store.stage(signed(4, replacement.privateKey), conditions).accepted, true);
            const fresh = installer.beginBoot(conditions);
            assert.equal(fresh.trialStarted, true);
            assert.equal(installer.finishBoot(fresh.bootId, true).confirmedSequence, 4);
            const confirmed = store.selectedPackage();
            store.close();
            store = openStartupLabStore(authorized);
            assert.deepEqual(store.selectedPackage(), confirmed);
        });
    }
});

test('a prepared package cannot replace the selection after OTA trust changes', async (t) => {
    const { openStartupLabStore, startupLabKeyAuthorization } =
        await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { startupLabInstaller } = await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const authority = generateKeyPairSync('ed25519');
    const replacement = generateKeyPairSync('ed25519');
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-ota-publication-race-'));
    const options = {
        databasePath: join(root, 'trial.sqlite'), baselinePackage: baseline,
        baselineSha256: createHash('sha256').update(baseline).digest('hex'),
        publicKey, authorityKey: authority.publicKey, profile: 'ssm-3.8.3-int-developer'
    };
    const conditions = { optedIn: true, converted: true, nowMs };
    const stale = openStartupLabStore(options);
    let current;
    let recovered;
    t.after(() => {
        current?.close();
        stale.close();
        rmSync(root, { recursive: true, force: true });
    });

    const baselineInstall = startupLabInstaller({ store: stale, root, python: process.env.PYTHON })
        .beginBoot(conditions).installation;
    assert.equal(stale.stage(request({ ...offer, sequence: 3 }, { packageBytes: candidate }), conditions).accepted, true);
    const selection = join(root, 'selected.json');
    const preparedDigest = createHash('sha256').update(candidate).digest('hex');
    const atPublicationBoundary = {
        ...stale,
        withSelectedPackage(publish) {
            // The real child has prepared and verified the candidate files at
            // this point. The former process has not published its selection.
            const manifest = JSON.parse(readFileSync(join(root, 'releases', preparedDigest, 'package.json'), 'utf8'));
            assert.equal(manifest.version, '0.3.1');
            assert.deepEqual(JSON.parse(readFileSync(selection, 'utf8')), baselineInstall);
            const change = { ...options, keyGeneration: 1, publicKey: replacement.publicKey };
            const authorizationSignature = sign(null, startupLabKeyAuthorization(change), authority.privateKey);
            current = openStartupLabStore({ ...change, authorizationSignature });
            recovered = startupLabInstaller({ store: current, root, python: process.env.PYTHON }).beginBoot(conditions);
            return stale.withSelectedPackage(publish);
        }
    };
    const formerInstaller = startupLabInstaller({ store: atPublicationBoundary, root, python: process.env.PYTHON });
    assert.throws(() => formerInstaller.beginBoot(conditions), /signing trust changed/u);
    assert.equal(recovered.reason, 'unconfirmed-boot-restored');
    assert.deepEqual(recovered.installation, baselineInstall);
    assert.deepEqual(JSON.parse(readFileSync(selection, 'utf8')), baselineInstall);
});

test('invalidates only the former launch when OTA trust changes during observation', async (t) => {
    const { openStartupLabStore, startupLabKeyAuthorization } =
        await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { observeStartupRollback, runStartupLabBoot, startupLabInstaller } =
        await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const authority = generateKeyPairSync('ed25519');
    const replacement = generateKeyPairSync('ed25519');
    const conditions = { optedIn: true, converted: true, nowMs };

    for (const recovery of ['after-observation', 'before-observation']) {
        await t.test(recovery, async (caseTest) => {
            const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-ota-display-trust-'));
            const options = {
                databasePath: join(root, 'trial.sqlite'), baselinePackage: baseline,
                baselineSha256: createHash('sha256').update(baseline).digest('hex'),
                publicKey, authorityKey: authority.publicKey, profile: 'ssm-3.8.3-int-developer'
            };
            const oldStore = openStartupLabStore(options);
            let newStore;
            caseTest.after(() => {
                newStore?.close();
                oldStore.close();
                rmSync(root, { recursive: true, force: true });
            });
            const installer = startupLabInstaller({ store: oldStore, root, python: process.env.PYTHON });
            const baselineInstall = installer.beginBoot(conditions).installation;
            const signed = request({ ...offer, sequence: 3 }, { packageBytes: candidate });
            const selection = join(root, 'selected.json');
            const readSelection = () => JSON.parse(readFileSync(selection, 'utf8'));
            assert.equal(oldStore.stage(signed, conditions).accepted, true);
            let launch;
            let released = false;
            let trustedInstaller;
            let nextBoot;
            let child;
            let exited;
            let renderer;
            const result = await runStartupLabBoot({ installer, root, conditions, timeoutMs: 15_000, observe: async (expected, signal) => {
                launch = expected;
                signal.addEventListener('abort', () => { released = true; }, { once: true });
                assert.equal(readSelection().version, '0.3.1');
                if (recovery === 'after-observation') {
                    child = spawn(process.execPath, ['-e',
                        'process.stdout.write(String(Math.floor(performance.timeOrigin))); process.stdin.resume();'],
                        { stdio: ['pipe', 'pipe', 'ignore'] });
                    caseTest.after(() => { if (child.exitCode === null) child.kill(); });
                    exited = once(child, 'exit');
                    const [ready] = await once(child.stdout, 'data');
                    renderer = { bootId: expected.bootId, launchId: expected.launchId,
                        systemBootId: '12345678-1234-1234-1234-1234567890ab', pid: child.pid, startTicks: String(ready) };
                }
                const change = { ...options, keyGeneration: 1, publicKey: replacement.publicKey };
                const authorizationSignature = sign(null, startupLabKeyAuthorization(change), authority.privateKey);
                newStore = openStartupLabStore({ ...change, authorizationSignature });
                trustedInstaller = startupLabInstaller({ store: newStore, root, python: process.env.PYTHON });
                if (recovery === 'before-observation') {
                    assert.deepEqual(trustedInstaller.beginBoot(conditions).installation, baselineInstall);
                    const newer = request({ ...offer, sequence: 4 }, { packageBytes: candidate });
                    newer.signature = sign(null, newer.metadata, replacement.privateKey);
                    assert.equal(newStore.stage(newer, conditions).accepted, true);
                    nextBoot = trustedInstaller.beginBoot(conditions);
                    assert.equal(nextBoot.trialStarted, true);
                    return null;
                }
                return { ...expected, initDone: true, rendererVisible: true, waitingScreenHidden: true };
            } });

            assert.deepEqual(result, { accepted: false, bootVerified: false, reason: 'signing-trust-changed',
                invalidatedLaunch: { bootId: launch.bootId, launchId: launch.launchId } });
            assert.equal(released, true);
            if (recovery === 'after-observation') {
                assert.equal(readSelection().version, '0.3.1');
                assert.deepEqual(trustedInstaller.beginBoot(conditions).installation, baselineInstall);
                const waiting = { bootId: renderer.bootId, launchId: renderer.launchId,
                    systemBootId: renderer.systemBootId, waitingScreenVisible: true, isCurrent: () => true };
                const rollback = {
                    invalidatedLaunch: result.invalidatedLaunch, renderer, baselineSha256: baselineInstall.packageSha256,
                    observeExit: () => ({ ...renderer, exitObserved: child.exitCode === 0 }),
                    observeWaiting: () => waiting,
                    verifySelection: () => trustedInstaller.verifySelection()
                };
                assert.deepEqual(await observeStartupRollback(rollback), { rollbackVerified: false });
                child.stdin.end();
                assert.deepEqual(await exited, [0, null]);
                assert.deepEqual(await observeStartupRollback(rollback), { rollbackVerified: true });
                assert.deepEqual(await observeStartupRollback({ ...rollback,
                    observeExit: () => ({ ...renderer, startTicks: '0', exitObserved: true }) }), { rollbackVerified: false });
                assert.deepEqual(await observeStartupRollback({ ...rollback,
                    observeWaiting: () => ({ ...waiting, systemBootId: '12345678-1234-1234-1234-1234567890ac' }) }),
                { rollbackVerified: false });
                assert.deepEqual(await observeStartupRollback({ ...rollback,
                    observeWaiting: () => ({ ...waiting, isCurrent: () => false }) }), { rollbackVerified: false });
                assert.deepEqual(await observeStartupRollback({ ...rollback, baselineSha256: '0'.repeat(64) }),
                    { rollbackVerified: false });
                let canceled = false;
                assert.deepEqual(await observeStartupRollback({ ...rollback, timeoutMs: 20,
                    observeExit: (_, signal) => new Promise(() => {
                        signal.addEventListener('abort', () => { canceled = true; }, { once: true });
                    }) }), { rollbackVerified: false });
                assert.equal(canceled, true);
            } else {
                assert.notEqual(nextBoot.bootId, launch.bootId);
                assert.deepEqual(readSelection(), nextBoot.installation);
                assert.equal(trustedInstaller.finishBoot(nextBoot.bootId, true).confirmedSequence, 4);
                assert.deepEqual(trustedInstaller.restoreBaseline().installation, baselineInstall);
            }
            assert.deepEqual(readSelection(), baselineInstall);
            const signedByReplacement = { ...signed,
                signature: sign(null, signed.metadata, replacement.privateKey) };
            assert.equal(newStore.stage(signedByReplacement, conditions).reason, 'expired-or-stale');
        });
    }
});

test('retains the signed confirmed package after offer expiry and rejects a replacement with a matching local digest', async (t) => {
    const { DatabaseSync } = await import('node:sqlite');
    const { openStartupLabStore } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { startupLabInstaller } = await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-confirmed-package-'));
    const options = {
        databasePath: join(root, 'trial.sqlite'), baselinePackage: baseline,
        baselineSha256: createHash('sha256').update(baseline).digest('hex'),
        publicKey, profile: 'ssm-3.8.3-int-developer'
    };
    const conditions = { optedIn: true, converted: true, nowMs };
    const signed = request({ ...offer, sequence: 4 }, { packageBytes: candidate });
    let store = openStartupLabStore(options);
    t.after(() => {
        store?.close();
        rmSync(root, { recursive: true, force: true });
    });
    let installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    const initial = installer.beginBoot(conditions).installation;
    assert.equal(store.stage(signed, conditions).accepted, true);
    const boot = installer.beginBoot(conditions);
    assert.equal(installer.finishBoot(boot.bootId, true).confirmedSequence, 4);
    assert.equal(installer.beginBoot({ ...conditions, nowMs: offer.expiresAtMs }).reason, 'confirmed-release');
    store.close();
    store = null;
    const fault = new DatabaseSync(options.databasePath);
    try {
        fault.prepare('UPDATE startup_lab SET candidate = ?, candidate_digest = ? WHERE id = 1')
            .run(baseline, options.baselineSha256);
    } finally {
        fault.close();
    }

    store = openStartupLabStore(options);
    assert.throws(() => store.selectedPackage(), /integrity check/);
    installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    assert.deepEqual(installer.beginBoot(conditions), {
        trialStarted: false, reason: 'confirmed-package-mismatch', baselineRestored: true,
        confirmedSequence: 4, installation: initial
    });
    assert.deepEqual(JSON.parse(readFileSync(join(root, 'selected.json'), 'utf8')), initial);
    assert.equal(store.finishBoot(boot.bootId, true).reason, 'boot-observation-mismatch');
    store.close();
    store = null;
    store = openStartupLabStore(options);
    assert.equal(store.selectedPackage().version, '0.3.0');
    assert.equal(store.stage(signed, conditions).reason, 'expired-or-stale');
    const newer = request({ ...offer, sequence: 5 }, { packageBytes: candidate });
    assert.equal(store.stage(newer, conditions).accepted, true);
    installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    const retry = installer.beginBoot(conditions);
    assert.equal(retry.trialStarted, true);
    assert.equal(installer.finishBoot(retry.bootId, true).confirmedSequence, 5);
});

test('commits only after the installed Startup passes the modeled SSM display handshake', async (t) => {
    const { openStartupLabStore } = await import('../../scripts/bootstrap/startup-ota-lab-store.mjs');
    const { observeStartupDisplays, runStartupLabBoot, startupLabInstaller } =
        await import('../../scripts/bootstrap/startup-ota-lab-installer.mjs');
    const { candidate, baseline, offer } = buildFixture();
    const root = mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-startup-ssm-ota-'));
    const store = openStartupLabStore({
        databasePath: join(root, 'trial.sqlite'), baselinePackage: baseline,
        baselineSha256: createHash('sha256').update(baseline).digest('hex'),
        publicKey, profile: 'ssm-3.8.3-int-developer'
    });
    t.after(() => {
        store.close();
        rmSync(root, { recursive: true, force: true });
    });
    const installer = startupLabInstaller({ store, root, python: process.env.PYTHON });
    const conditions = { optedIn: true, converted: true, nowMs };
    let sequence = 3;
    const nextOffer = () => request({ ...offer, sequence: sequence++ }, { packageBytes: candidate });
    const baselineInstall = installer.beginBoot(conditions).installation;

    function observeFromManager(expected, { acknowledge = true, directory = expected.loadedDirectory } = {}) {
        const manager = systemManager([], { packageDirectories: () => [directory] });
        manager.request('POST', '/skill/refresh');
        assert.equal(selectStartup(manager, { startSkill: 'openjibo-startup', singleSkill: true }), true);
        const socket = manager.openSkillSocket();
        if (acknowledge) manager.acceptInitDone(socket);
        return { bootId: expected.bootId, launchId: expected.launchId, ...manager.observeSkill() };
    }

    function observeRenderer(expected, signal, { reload = false, skillOnly = false, afterReport } = {}) {
        const ipcMain = new EventEmitter();
        const selectedUrl = pathToFileURL(join(expected.loadedDirectory, 'index.html')).href;
        const contents = Object.assign(new EventEmitter(), {
            getURL: () => contents.url,
            url: '',
            isCrashed: () => false,
            isLoadingMainFrame: () => contents.loading,
            loading: false
        });
        const manager = systemManager([], {
            packageDirectories: () => [expected.loadedDirectory],
            onInitDone: (sender) => {
                assert.equal(sender, manager.windows[0]);
                ipcMain.emit('init-done', { sender: contents });
            }
        });
        manager.request('POST', '/skill/refresh');
        assert.equal(selectStartup(manager, { startSkill: 'openjibo-startup', singleSkill: true }), true);
        const waiting = { isVisible: () => manager.display.waiting };
        const skill = { webContents: contents, isVisible: () => manager.windows[0].visible };
        const receipt = new Promise((resolve) => {
            const observer = skillOnly ? healthObserver.observeStartupSkill : healthObserver.observeStartupHealth;
            const cancel = observer({
                expected, ipcMain, getWaitingWindow: () => waiting, getSkillWindow: () => skill, timeoutMs: 500,
                awaitNavigation: true
            }, resolve);
            signal.addEventListener('abort', cancel, { once: true });
        });
        contents.loading = true;
        contents.emit('did-start-loading');
        contents.url = selectedUrl;
        contents.emit('did-navigate', {}, selectedUrl);
        if (reload) contents.emit('did-start-loading');
        manager.acceptInitDone(manager.openSkillSocket());
        contents.loading = false;
        return receipt.then((observation) => {
            if (!skillOnly) {
                assert.equal(ipcMain.listenerCount('init-done'), 0);
                assert.deepEqual(contents.eventNames(), []);
            }
            if (afterReport) afterReport(contents, observation);
            return observation;
        });
    }

    for (const observe of [
        (expected) => observeFromManager(expected, { acknowledge: false }),
        (expected) => observeFromManager(expected, { directory: join(root, baselineInstall.relativeDirectory) }),
        (expected) => {
            const copy = join(root, 'unselected-copy');
            cpSync(expected.loadedDirectory, copy, { recursive: true });
            return observeFromManager(expected, { directory: copy });
        },
        (expected) => ({ ...observeFromManager(expected), bootId: 'previous-boot' }),
        (expected) => ({ ...observeFromManager(expected), launchId: 'previous-launch' })
    ]) {
        const signed = nextOffer();
        assert.equal(store.stage(signed, conditions).accepted, true);
        const result = await runStartupLabBoot({ installer, root, conditions, observe });
        assert.equal(result.reason, 'health-observation-mismatch');
        assert.equal(result.bootVerified, false);
        assert.deepEqual(result.installation, baselineInstall);
        assert.equal(store.stage(signed, conditions).reason, 'expired-or-stale');
    }
    const timeoutOffer = nextOffer();
    assert.equal(store.stage(timeoutOffer, conditions).accepted, true);
    let aborted = false;
    const timedOut = await runStartupLabBoot({ installer, root, conditions, timeoutMs: 15,
        observe: (_, signal) => new Promise(() => {
            signal.addEventListener('abort', () => { aborted = true; });
        }) });
    assert.equal(timedOut.reason, 'health-timeout');
    assert.equal(aborted, true);
    assert.deepEqual(timedOut.installation, baselineInstall);
    assert.equal(store.stage(timeoutOffer, conditions).reason, 'expired-or-stale');

    const lateOffer = nextOffer();
    assert.equal(store.stage(lateOffer, conditions).accepted, true);
    const late = await runStartupLabBoot({ installer, root, conditions, timeoutMs: 10, observe: (expected) => {
        Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 30);
        return observeFromManager(expected);
    } });
    assert.equal(late.reason, 'health-timeout');
    assert.equal(late.bootVerified, false);
    assert.deepEqual(late.installation, baselineInstall);
    assert.equal(store.stage(lateOffer, conditions).reason, 'expired-or-stale');

    if (process.platform !== 'win32') {
        assert.equal(store.stage(nextOffer(), conditions).accepted, true);
        const reloaded = await runStartupLabBoot({ installer, root, conditions,
            observe: (expected, signal) => observeRenderer(expected, signal, { reload: true }) });
        assert.equal(reloaded.reason, 'health-observation-mismatch');
        assert.deepEqual(reloaded.installation, baselineInstall);
    }

    assert.equal(store.stage(nextOffer(), conditions).accepted, true);
    const confirmed = await runStartupLabBoot({ installer, root, conditions,
        observe: process.platform === 'win32' ? (expected) => observeFromManager(expected) : observeRenderer });
    assert.deepEqual(confirmed, { accepted: true, confirmedSequence: sequence - 1, bootVerified: true });
    assert.equal(store.selectedPackage().version, '0.3.1');
    assert.deepEqual(installer.withdrawStagedOffer(), { stagedOfferWithdrawn: false });
    installer.restoreBaseline();
    const next = nextOffer();
    assert.equal(store.stage(next, conditions).accepted, true);
    let withdrawal;
    const withdrawn = await runStartupLabBoot({ installer, root, conditions, observe: (expected) => {
        const observation = observeFromManager(expected);
        withdrawal = installer.withdrawStagedOffer();
        return observation;
    } });
    assert.deepEqual(withdrawal, { stagedOfferWithdrawn: true, baselineRestored: true, installation: baselineInstall });
    assert.deepEqual(withdrawn, { accepted: false, bootVerified: false, reason: 'boot-observation-mismatch' });
    assert.deepEqual(JSON.parse(readFileSync(join(root, 'selected.json'), 'utf8')), baselineInstall);
    assert.equal(store.stage(next, conditions).reason, 'expired-or-stale');

    const waitingReport = ({ bootId, launchId }) => ({
        bootId, launchId, waitingScreenHidden: true, isCurrent: () => true
    });
    function observeWaitingWindow(expected, signal, reappear = false) {
        const window = Object.assign(new EventEmitter(), { visible: true, isVisible() { return this.visible; } });
        return new Promise((resolve) => {
            const stop = healthObserver.observeStartupWaiting({
                expected, getWaitingWindow: () => window, timeoutMs: 500
            }, resolve);
            signal.addEventListener('abort', stop, { once: true });
            window.visible = false;
            window.emit('hide');
            if (reappear) {
                window.visible = true;
                window.emit('show');
            }
        });
    }
    const skillReport = (expected) => ({
        ...observeFromManager(expected), isCurrent: () => true
    });
    let skillIsCurrent;
    let releaseWaiting;
    let reloadInvalidated;
    let missingObserverAborted = false;
    let missingRecheckAborted = false;
    const splitCases = [
        {
            observeSkill: skillReport,
            observeWaiting: (expected) => waitingReport({ ...expected, bootId: 'previous-boot' }),
            reason: 'health-observation-mismatch'
        },
        {
            observeSkill: skillReport,
            observeWaiting: (expected) => waitingReport({ ...expected, launchId: 'previous-launch' }),
            reason: 'health-observation-mismatch'
        },
        {
            observeSkill: (expected) => ({ ...skillReport(expected), launchId: 'previous-launch' }),
            observeWaiting: waitingReport,
            reason: 'health-observation-mismatch'
        },
        {
            observeSkill: skillReport,
            observeWaiting: (expected, signal) => observeWaitingWindow(expected, signal, true),
            reason: 'health-observation-mismatch'
        },
        process.platform === 'win32' ? {
            observeSkill: (expected) => {
                skillIsCurrent = true;
                return { ...skillReport(expected), isCurrent: () => skillIsCurrent };
            },
            observeWaiting: async (expected) => {
                await Promise.resolve();
                skillIsCurrent = false;
                return waitingReport(expected);
            },
            reason: 'health-observation-mismatch'
        } : {
            observeSkill: (expected, signal) => observeRenderer(expected, signal, {
                skillOnly: true,
                afterReport: (contents, observation) => {
                    const wasCurrent = observation?.isCurrent();
                    try {
                        contents.emit('did-start-loading');
                        reloadInvalidated = wasCurrent === true && observation?.isCurrent() === false;
                    } finally {
                        releaseWaiting();
                    }
                }
            }),
            observeWaiting: (expected) => new Promise((resolve) => {
                releaseWaiting = () => resolve(waitingReport(expected));
            }),
            reason: 'health-observation-mismatch'
        },
        {
            observeSkill: skillReport,
            observeWaiting: (_, signal) => new Promise((resolve) => {
                signal.addEventListener('abort', () => {
                    missingObserverAborted = true;
                    resolve(null);
                }, { once: true });
            }),
            reason: 'health-timeout',
            timeoutMs: 25
        },
        {
            observeSkill: (expected) => ({
                ...skillReport(expected),
                isCurrent: (signal) => new Promise((resolve) => {
                    signal.addEventListener('abort', () => {
                        missingRecheckAborted = true;
                        resolve(false);
                    }, { once: true });
                })
            }),
            observeWaiting: waitingReport,
            reason: 'health-timeout',
            timeoutMs: 25
        }
    ];
    for (const { reason, timeoutMs, ...adapters } of splitCases) {
        const signed = nextOffer();
        assert.equal(store.stage(signed, conditions).accepted, true);
        const failed = await runStartupLabBoot({ installer, root, conditions, timeoutMs,
            observe: observeStartupDisplays(adapters) });
        assert.equal(failed.reason, reason);
        assert.equal(failed.bootVerified, false);
        assert.deepEqual(failed.installation, baselineInstall);
        assert.equal(store.stage(signed, conditions).reason, 'expired-or-stale');
    }
    assert.equal(missingObserverAborted, true);
    assert.equal(missingRecheckAborted, true);
    if (process.platform !== 'win32') assert.equal(reloadInvalidated, true);
    assert.equal(store.stage(nextOffer(), conditions).accepted, true);
    const splitConfirmed = await runStartupLabBoot({ installer, root, conditions,
        observe: observeStartupDisplays({
            observeSkill: process.platform === 'win32' ? skillReport :
                (expected, signal) => observeRenderer(expected, signal, { skillOnly: true }),
            observeWaiting: observeWaitingWindow
        }) });
    assert.deepEqual(splitConfirmed, { accepted: true, confirmedSequence: sequence - 1, bootVerified: true });

    function reportFromProcess(role, current, exits) {
        return async (expected, signal) => {
            const worker = spawn(process.execPath, ['-e', `
                const role = ${JSON.stringify(role)};
                let bootId;
                let launchId;
                process.on('message', (request) => {
                    if (request.kind === 'report') {
                        ({ bootId, launchId } = request.expected);
                        process.send(role === 'skill' ?
                            { ...request.expected, initDone: true, rendererVisible: true } :
                            { bootId, launchId, waitingScreenHidden: true });
                    } else {
                        process.send({ bootId, launchId,
                            current: request.bootId === bootId && request.launchId === launchId && ${current} });
                    }
                });
                process.on('disconnect', () => process.exit(0));
            `], { stdio: ['ignore', 'ignore', 'ignore', 'ipc'] });
            exits.push(once(worker, 'exit'));
            signal.addEventListener('abort', () => {
                if (worker.connected) worker.disconnect();
            }, { once: true });
            const ready = once(worker, 'message');
            worker.send({ kind: 'report', expected });
            const [report] = await ready;
            return {
                ...report,
                isCurrent: async () => {
                    if (!worker.connected) return false;
                    const reply = once(worker, 'message');
                    worker.send({ kind: 'recheck', bootId: expected.bootId, launchId: expected.launchId });
                    const [fresh] = await reply;
                    return fresh.bootId === expected.bootId && fresh.launchId === expected.launchId && fresh.current === true;
                }
            };
        };
    }

    installer.restoreBaseline();
    for (const waitingCurrent of [false, true]) {
        assert.equal(store.stage(nextOffer(), conditions).accepted, true);
        const exits = [];
        const observed = await runStartupLabBoot({ installer, root, conditions,
            observe: observeStartupDisplays({
                observeSkill: reportFromProcess('skill', true, exits),
                observeWaiting: reportFromProcess('waiting', waitingCurrent, exits)
            }) });
        assert.equal(observed.bootVerified, waitingCurrent);
        const stopped = await Promise.all(exits);
        assert.deepEqual(stopped, [[0, null], [0, null]]);
        if (!waitingCurrent) assert.deepEqual(observed.installation, baselineInstall);
    }
});
