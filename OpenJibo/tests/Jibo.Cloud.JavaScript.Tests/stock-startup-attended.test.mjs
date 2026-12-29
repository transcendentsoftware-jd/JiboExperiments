import assert from 'node:assert/strict';
import { execFile, execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, writeFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { promisify } from 'node:util';
import { runInNewContext } from 'node:vm';
import { prepareAdmission, prepareAdmissionFile } from '../../scripts/bootstrap/prepare-stock-startup-admission.mjs';
import { prepareRegistryConfig } from '../../scripts/bootstrap/prepare-stock-startup-registry-config.mjs';
import { prepareWaiting } from '../../scripts/bootstrap/prepare-stock-startup-skill-host.mjs';
import attended from '../../robot/startup-launcher/stock-startup-attended.js';
import ota from '../../robot/startup-launcher/stock-startup-ota.js';
import runner from '../../robot/startup-launcher/stock-startup-study-runner.js';
import supervisor from '../../robot/startup-launcher/stock-startup-supervisor.js';
import waitingHook from '../../robot/startup-launcher/stock-startup-waiting-hook.js';
import waitingRecovery from '../../robot/startup-launcher/stock-startup-waiting-recovery.js';

const stockFixture = `
function ready() {
    if (!electron_1.app.isReady()) {
        events.push('stock-ready-handler');
    }
}
function createWaiting(indexPath) {
    this.skillWindow.loadURL('file://' + indexPath);
    this.skillWindow.once('did-finish-load', () => {
        this.skillWindow.show();
    });
}
ready();
`;

test('detached qualification requires matching rollback, replay, and discovery receipts', t => {
    const dir = mkdtempSync(join(tmpdir(), 'oj-detached-qualification-'));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const write = (name, value) => writeFileSync(join(dir, name), JSON.stringify(value), { mode: 0o600 });
    const bootId = '61f223cd-33d0-4142-8ce5-655262205fee';
    const recoveryBootId = '5b1242ef-2a6e-4ba3-9a92-92fabe7e3151';
    const launchId = '4'.repeat(32);
    const sequence = 2;
    write('pre-recovery-identifiers.private.json', { sequence, bootId, launchId });
    write('gate.private.json', { maintenanceApplied: true, aliasRemoved: true, bootId: recoveryBootId,
        launchId, sequenceFloor: sequence, nativeConfig: '/fixture/system-manager.json' });
    write('final-rollback.private.json', { result: { state: 'baseline-restored',
        journal: { phase: 'baseline', sequenceFloor: sequence },
        rollbackEvidence: { sequence, launchId, launchBootId: bootId, recoveryBootId,
            rendererExitVerified: true, rendererExitVerifiedBeforeCleanupTerminate: false,
            waitingScreenRecheckedAfterExitProof: true } } });
    writeFileSync(join(dir, 'recovery-boot-id'), recoveryBootId, { mode: 0o600 });
    const replay = { consumedApprovalRefused: true, journalUnchanged: true, outsideMaintenance: true,
        clockSimulatedInsideApprovalWindow: true, journalPhase: 'baseline', sequenceFloor: sequence };
    const discovery = { ordinarySkillDiscoveredBefore: true, fencedRegistryEmpty: true,
        ordinarySkillDiscoveredAfter: true, ordinaryManifestUnchanged: true, skillLaunched: false };
    const verifier = fileURLToPath(new URL('../../scripts/bootstrap/verify-detached-startup-qualification.py', import.meta.url));
    const verify = () => execFileSync(process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3'), [
        '-I', '-B', verifier, '--recovery-directory', dir,
        '--replay-receipt', join(dir, 'replay.json'), '--discovery-receipt', join(dir, 'discovery.json'),
    ], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
    const refused = pattern => assert.throws(verify, error =>
        error.status === 1 && error.stdout === '' && pattern.test(error.stderr));

    write('replay.json', replay);
    write('discovery.json', discovery);
    assert.deepEqual(JSON.parse(verify()), {
        coldBootReceiptsMatch: true, sequence, waitingScreenRecheckedAfterExitProof: true,
        rendererExitVerified: true, evidenceScope: 'detached-separate-checks',
        consumedApprovalRefusedOutsideMaintenance: true, unrelatedSkillPreserved: true,
    });
    write('replay.json', { ...replay, sequenceFloor: sequence + 1 });
    refused(/does not preserve the baseline sequence/);
    for (const flag of [false, undefined]) {
        write('replay.json', { ...replay, consumedApprovalRefused: flag });
        refused(/must confirm consumedApprovalRefused/);
    }
    write('replay.json', replay);
    for (const flag of [false, undefined]) {
        write('discovery.json', { ...discovery, ordinaryManifestUnchanged: flag });
        refused(/must confirm ordinaryManifestUnchanged/);
    }
});

test('legacy hook journals can restore and clean up with the recorded hashes', {
    skip: process.platform !== 'linux',
}, t => {
    const dir = mkdtempSync(join(realpathSync.native(tmpdir()), 'oj-legacy-hooks-'));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const lib = join(dir, 'lib');
    const state = join(dir, 'state');
    const bundle = join(dir, 'bundle');
    const installed = join(lib, 'openjibo-startup-ota');
    for (const folder of [lib, state, bundle, installed]) mkdirSync(folder, { mode: 0o700 });
    const write = (file, value) => writeFileSync(file, value, { mode: 0o600 });
    const digest = value => createHash('sha256').update(value).digest('hex');
    const bootEntry = join(dir, 'S78');
    const reviewedBoot = 'reviewed stock boot entry';
    const stock = {
        'skills-main-process.js': { bytes: Buffer.from('stock skill entry').toString('base64'), uid: process.getuid(),
            gid: process.getgid(), mode: 0o600 },
        'main-process.js': { bytes: Buffer.from('stock waiting entry').toString('base64'), uid: process.getuid(),
            gid: process.getgid(), mode: 0o600 },
    };
    const script = readFileSync(new URL('../../scripts/bootstrap/study-startup-hook-transaction.js', import.meta.url), 'utf8')
        .replace('758343d9f4d44cf67e18557cce0c945c7fdd88b80360e263dfcde5ac8e7cb8fc',
            digest(Buffer.from(stock['skills-main-process.js'].bytes, 'base64')))
        .replace('5dcad186368b4034ae18d7a1276a3170dc721dccb4e7eb914d22c7df15305888',
            digest(Buffer.from(stock['main-process.js'].bytes, 'base64')))
        .replace("'/etc/init.d/S78jibo-system-manager'", JSON.stringify(bootEntry))
        .replace('aa5a7f9a6bb15edc4d41d72d76b2614cf3ddc26b568b817799bfa7a0fd5332e8', digest(reviewedBoot));
    const module = { exports: {} };
    runInNewContext(script, { module, require: createRequire(import.meta.url), Buffer, process });
    const { transact, names, hooks } = module.exports;
    const manifest = { entries: {}, hooks: {} };
    for (const name of names) {
        const candidate = 'candidate ' + name;
        write(join(lib, name), candidate);
        manifest.entries[name] = digest(candidate);
    }
    for (const name of hooks) {
        if (name === 'stock-startup-registry-fence.js') continue;
        write(join(installed, name), name);
        manifest.hooks[name] = digest(name);
    }
    const manifestText = JSON.stringify(manifest);
    const manifestPin = digest(manifestText);
    write(join(bundle, 'manifest.json'), manifestText);
    const journal = join(state, 'hook-transaction.json');
    write(journal, JSON.stringify({ lib, manifest, manifestPin, stock, restoredBoot: null }));
    assert.throws(() => transact('install', lib, state, bundle, manifestPin), /Unexpected manifest fields/);
    assert.equal(transact('status', lib, state).hooksPresent, true);
    assert.equal(transact('restore', lib, state).originalEntriesRestored, true);
    assert.throws(() => transact('cleanup', lib, state), /observe a later boot/);
    const restored = JSON.parse(readFileSync(journal, 'utf8'));
    write(journal, JSON.stringify({ ...restored, restoredBoot: '11111111-1111-4111-8111-111111111111' }));
    const retained = join(installed, 'stock-startup-ota.js');
    write(retained, 'changed');
    assert.throws(() => transact('cleanup', lib, state), /Unexpected hook file/);
    assert.equal(existsSync(retained), true);
    write(retained, 'stock-startup-ota.js');
    assert.throws(() => transact('cleanup', lib, state), { code: 'ENOENT' });
    writeFileSync(bootEntry, 'gated boot entry', { mode: 0o700 });
    assert.throws(() => transact('cleanup', lib, state), /Restore and verify the stock S78/);
    assert.equal(existsSync(retained), true);
    writeFileSync(bootEntry, reviewedBoot, { mode: 0o700 });
    assert.equal(transact('cleanup', lib, state).hooksRemoved, true);
    assert.equal(existsSync(installed), false);
});

test('the admission preparer pins input, inserts the gate before startup, and refuses overwrite', async (t) => {
    const dir = mkdtempSync(join(realpathSync.native(tmpdir()), 'oj-admission-'));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    const input = join(dir, 'stock');
    const output = join(dir, 'candidate');
    const launch = '    $BIN_DIR/$PROCESS -c $CFG_DIR/$PROCESS.json --daemon';
    const stock = '#!/bin/sh\nstart() {\n    check_mode\n' + launch + '\n}\n';
    writeFileSync(input, stock);
    const hash = createHash('sha256').update(stock).digest('hex');
    assert.throws(() => prepareAdmission(stock.replace(launch, '')), /unique stock start/);
    assert.throws(() => prepareAdmission(stock + launch), /unique stock start/);
    await assert.rejects(prepareAdmissionFile(input, output), /SHA-256/);
    await prepareAdmissionFile(input, output, hash);
    const candidate = readFileSync(output, 'utf8');
    assert.match(candidate, /check_mode[\s\S]+if check_running[\s\S]+beforeNativeStart[\s\S]+\$BIN_DIR\/\$PROCESS/);
    if (process.platform === 'linux') execFileSync('sh', ['-n', output]);
    await assert.rejects(prepareAdmissionFile(input, output, hash), { code: 'EEXIST' });
    assert.equal(readFileSync(output, 'utf8'), candidate);

    const labCandidate = join(dir, 'candidate-192');
    await assert.rejects(prepareAdmissionFile(input, labCandidate, hash, 'unknown'), /Unknown stock Startup/);
    await prepareAdmissionFile(input, labCandidate, hash, 'ssm-14.2.9');
    assert.ok(candidate.includes('ELECTRON_RUN_AS_NODE=1 /usr/local/electron/electron'));
    assert.equal(readFileSync(labCandidate, 'utf8'),
        candidate.replace('/usr/local/electron/electron', '/usr/bin/electron/electron'));
    if (process.platform === 'linux') execFileSync('sh', ['-n', labCandidate]);
});

test('the detached config preparer redirects both discovery sets without changing other settings', () => {
    const input = { WebCore: { serverPort: 8585 }, SystemManager: {
        registryPort: 8181, skill: { path: { jibo: ['/stock/jibo'], devs: ['/stock/dev'] } },
    } };
    assert.deepEqual(JSON.parse(prepareRegistryConfig(JSON.stringify(input), '/lab/fenced')), {
        WebCore: { serverPort: 8585 }, SystemManager: {
            registryPort: 8181, skill: { path: { jibo: ['/lab/fenced/jibo'], devs: ['/lab/fenced/developer'] } },
        },
    });
    assert.throws(() => prepareRegistryConfig(JSON.stringify(input), '/lab/../fenced'), /normalized maintenance root/);
    input.SystemManager.skill.path.extra = ['/stock/unchecked'];
    assert.throws(() => prepareRegistryConfig(JSON.stringify(input), '/lab/fenced'), /both discovery paths/);
});

test('the generated boot entry serializes concurrent native starts until the daemon command returns',
    { skip: process.platform !== 'linux' }, (t) => {
        const dir = mkdtempSync(join(realpathSync.native(tmpdir()), 'oj-admission-lock-'));
        t.after(() => rmSync(dir, { recursive: true, force: true }));
        const stock = '#!/bin/sh\ncheck_running() { return 1; }\nstart() {\n' +
            '    $BIN_DIR/$PROCESS -c $CFG_DIR/$PROCESS.json --daemon\n}\nstart\n';
        const candidate = prepareAdmission(stock)
            .replace('/run/openjibo-startup-admission.lock', '"$FIXTURE/lock"')
            .replace('/usr/local/electron/electron', '/bin/true');
        writeFileSync(join(dir, 'entry'), candidate);
        writeFileSync(join(dir, 'daemon'), '#!/bin/sh\nset -eu\n' +
            'test ! -e /proc/self/fd/9\n' +
            'printf "started\\n" >> "$FIXTURE/starts"\n' +
            'for i in $(seq 1 100); do test ! -e "$FIXTURE/release" || exit 0; sleep .05; done\n' +
            'exit 1\n', { mode: 0o700 });
        execFileSync('sh', ['-eu', '-c', [
            'sh "$FIXTURE/entry" & first=$!',
            'trap \'touch "$FIXTURE/release"; wait "$first" || true\' EXIT',
            'for i in $(seq 1 100); do [ ! -s "$FIXTURE/starts" ] || break; sleep .02; done',
            'test -s "$FIXTURE/starts"',
            'if sh "$FIXTURE/entry" 2>"$FIXTURE/error"; then exit 1; fi',
            'grep -q "start is already in progress" "$FIXTURE/error"',
            'test "$(wc -l < "$FIXTURE/starts")" -eq 1',
            'touch "$FIXTURE/release"',
            'wait "$first"',
            'sh "$FIXTURE/entry"',
            'test "$(wc -l < "$FIXTURE/starts")" -eq 2',
        ].join('\n')], { env: { ...process.env, FIXTURE: dir, BIN_DIR: dir, CFG_DIR: dir, PROCESS: 'daemon' },
            timeout: 7000 });
    });

test('the generated waiting entry starts an opted-in operator endpoint before stock readiness', () => {
    const events = [];
    const env = { OPENJIBO_STARTUP_OTA_RECOVERY: '1' };
    const options = { attended: true };
    runInNewContext(prepareWaiting(stockFixture), {
        events, process: { env }, __dirname: '/fixture',
        electron_1: { app: { isReady: () => false } },
        log: { error: msg => assert.fail(msg) },
        require(name) {
            switch (name) {
            case 'path': return { join };
            case 'fs': return { existsSync: () => true };
            case join('/fixture', 'openjibo-startup-ota/waiting-recovery-config.js'): return options;
            case './openjibo-startup-ota/stock-startup-attended.js':
                return { start: config => {
                    assert.equal(config, options);
                    events.push('operator-entry');
                    return Promise.resolve();
                } };
            default: throw new Error('Unexpected module: ' + name);
            }
        }
    });
    assert.deepEqual(events, ['operator-entry', 'stock-ready-handler']);
    assert.equal(env.OPENJIBO_STARTUP_OTA_RECOVERY, undefined);
});

test('without attended config, stock readiness continues and the operator endpoint stays off', () => {
    const events = [];
    runInNewContext(prepareWaiting(stockFixture), {
        events, process: { env: {} }, __dirname: '/fixture',
        electron_1: { app: { isReady: () => false } },
        log: { error: msg => assert.fail(msg) },
        require(name) {
            if (name === 'path') return { join };
            if (name === 'fs') return { existsSync: () => false };
            throw new Error('Unexpected module: ' + name);
        }
    });
    assert.deepEqual(events, ['stock-ready-handler']);
});

test('the local operator entry verifies the packet, serializes commands, and invokes rollback', {
    skip: process.platform !== 'linux',
    timeout: 10000
}, async t => {
    const dir = mkdtempSync(join(realpathSync.native(tmpdir()), 'oj-attended-'));
    t.after(() => rmSync(dir, { recursive: true, force: true }));
    for (const name of ['ota', 'control', 'packet', 'packet/candidate']) mkdirSync(join(dir, name), { mode: 0o700 });
    const fixturePath = process.env.OPENJIBO_STOCK_OTA_FIXTURE;
    const fixtureSource = fileURLToPath(new URL('./stock-startup-ota.test.mjs', import.meta.url));
    const fixtureBytes = fixturePath ? readFileSync(fixturePath, 'utf8') :
        execFileSync(process.execPath, [fixtureSource, '--fixture-only'], { encoding: 'utf8' });
    const parsed = JSON.parse(fixtureBytes,
        (_, v) => v?.type === 'Buffer' ? Buffer.from(v.data) : v);
    const source = parsed.packets[0];
    const sha = value => createHash('sha256').update(value).digest('hex');
    const metadata = JSON.parse(source.metadata);
    const config = {
        ota: { root: join(dir, 'ota'), device: metadata.device, profile: metadata.profile, optedIn: true,
            converted: true, publicKey: parsed.publicKey, publicKeySha256: sha(parsed.publicKey),
            baselineHashes: parsed.baselineHashes },
        attended: { controlDirectory: join(dir, 'control'), packetDirectory: join(dir, 'packet'),
            expectedFloor: 1, observationMs: 8, approvalSha256: sha(source.metadata) },
    };
    const approval = join(dir, 'packet', 'approval.json');
    const journal = join(dir, 'ota', 'ota-state.json');
    const write = (name, value) => writeFileSync(name, value, { mode: 0o600 });
    write(approval, source.metadata);
    write(join(dir, 'packet', 'approval.sig'), source.signature);
    for (const [name, bytes] of Object.entries(source.files)) write(join(dir, 'packet', 'candidate', name), bytes);
    ota.initialize(config.ota, parsed.baselineFiles);
    const baselineJournal = readFileSync(journal);
    const change = (fields) => write(journal, JSON.stringify({ ...JSON.parse(baselineJournal), ...fields }));
    const disabled = supervisor.open({ ...config.ota, authorizeTrial() { throw new Error('disabled'); } }, {}, 20);
    await assert.rejects(disabled.run(source), /disabled/);
    assert.deepEqual(readFileSync(journal), baselineJournal);
    const oldRollback = runner.rollback;
    const oldOpen = waitingRecovery.open;
    const oldAwaitWaiting = waitingHook.awaitInitialWaiting;
    t.after(() => {
        runner.rollback = oldRollback;
        waitingRecovery.open = oldOpen;
        waitingHook.awaitInitialWaiting = oldAwaitWaiting;
    });

    let release, active;
    const running = new Promise(resolve => { active = resolve; });
    const hold = new Promise(resolve => { release = resolve; });
    const calls = [];
    const boot = readFileSync('/proc/sys/kernel/random/boot_id', 'utf8').trim();
    const rollbackEvidence = {
        sequence: metadata.sequence,
        launchId: '3'.repeat(32),
        launchBootId: boot,
        recoveryBootId: boot,
        rendererExitVerified: true,
        rendererExitVerifiedBeforeCleanupTerminate: true,
        waitingScreenRecheckedAfterExitProof: true,
    };
    const startupEvidence = { ...rollbackEvidence, sequence: 1, launchId: '2'.repeat(32),
        launchBootId: '11111111-1111-4111-8111-111111111111', rendererExitVerifiedBeforeCleanupTerminate: false };
    let refuseLaunch = true;
    waitingHook.awaitInitialWaiting = async () => () => true;
    waitingRecovery.open = options => {
        assert.equal(options, config);
        return { async run(packet, onTrial) {
            assert.deepEqual(packet, source);
            if (refuseLaunch) throw new Error('Fenced maintenance refuses new trials');
            calls.push('run');
            active();
            await hold;
            return onTrial({ state: 'confirmed' }, () => {
                change({ floor: metadata.sequence });
                return { state: 'baseline-restored', rollbackEvidence, directory: '/private/fixture' };
            });
        } };
    };
    runner.rollback = async (options) => {
        assert.equal(options, config);
        calls.push('rollback');
        change({ floor: JSON.parse(readFileSync(journal, 'utf8')).floor });
        return { state: 'baseline-restored', rollbackEvidence: startupEvidence };
    };

    change({ phase: 'rollback', floor: 1, launch: { fixture: true } });
    const server = await attended.start(config);
    t.after(async () => new Promise(resolve => server.close(resolve)));
    const cli = fileURLToPath(new URL('../../robot/startup-launcher/stock-startup-attended.js', import.meta.url));
    const command = async name => (await promisify(execFile)(process.execPath, [cli, config.attended.controlDirectory, name])).stdout;
    assert.match(await command('status'), /"phase":"baseline","sequenceFloor":1/);
    assert.deepEqual(JSON.parse(await command('rollback')).result, {
        state: 'baseline-restored', journal: { phase: 'baseline', sequenceFloor: 1 }, rollbackEvidence: startupEvidence,
    });
    await assert.rejects(command('launch-proof'), error => /No confirmed Startup launch/.test(error.stdout));
    write(approval, Buffer.concat([source.metadata, Buffer.from(' ')]));
    await assert.rejects(command('run'), error => /approval pin does not match/.test(error.stdout));
    assert.deepEqual(calls, ['rollback']);
    write(approval, source.metadata);
    await assert.rejects(command('run'), error => /Fenced maintenance refuses new trials/.test(error.stdout));
    assert.deepEqual(JSON.parse(await command('rollback')).result.rollbackEvidence, startupEvidence);
    refuseLaunch = false;
    const live = promisify(execFile)(process.execPath, [cli, config.attended.controlDirectory, 'run']);
    const liveCue = new Promise((resolve, reject) => {
        let output = '';
        live.child.stdout.setEncoding('utf8').on('data', chunk => {
            output += chunk;
            if (output.includes('\n')) resolve(JSON.parse(output.split('\n')[0]));
        });
        live.then(() => reject(new Error('The trial ended before a cue was read.')), reject);
    });
    let launchProof, launchProofResponse;
    try {
        await running;
        assert.deepEqual(await liveCue, { watchScreen: true, observationMs: 8 });
        assert.deepEqual(JSON.parse(await command('status')).result, { phase: 'baseline', sequenceFloor: 1 });
        await assert.rejects(command('rollback'), error => /already running/.test(error.stdout));
        await assert.rejects(command('run'), error => /already running/.test(error.stdout));
        change({ phase: 'confirmed', floor: metadata.sequence,
            launch: { bootId: 'stale-boot', launchId: rollbackEvidence.launchId } });
        await assert.rejects(command('launch-proof'), error => /No confirmed Startup launch/.test(error.stdout));
        change({ phase: 'confirmed', floor: metadata.sequence,
            launch: { bootId: boot, launchId: rollbackEvidence.launchId, loadedDirectory: '/private/fixture' } });
        launchProofResponse = await command('launch-proof');
        launchProof = JSON.parse(launchProofResponse).result;
        assert.deepEqual(launchProof, { sequence: metadata.sequence, bootId: boot, launchId: rollbackEvidence.launchId });
    } finally { release(); }
    const transcript = (await live).stdout;
    const output = transcript.trim().split('\n');
    const completed = JSON.parse(output[output.length - 1]).result;
    assert.equal(completed.state, 'baseline-restored');
    assert.deepEqual(completed.rollbackEvidence, rollbackEvidence);
    assert.equal(completed.directory, undefined);
    assert.deepEqual(JSON.parse(await command('rollback')).result, completed);
    const receipt = join(dir, 'receipt.jsonl');
    write(receipt, transcript);
    const preCrashReceipt = join(dir, 'pre-crash.json');
    write(preCrashReceipt, launchProofResponse);
    const verifier = fileURLToPath(new URL('../../scripts/bootstrap/verify-startup-crash-receipt.py', import.meta.url));
    const verifyWith = (...args) => execFileSync(process.env.PYTHON || 'python3', [
        '-I', '-B', verifier, receipt, '--sequence', String(metadata.sequence),
        ...args,
    ], { encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] });
    const verify = launchId => verifyWith('--boot-id', launchProof.bootId, '--launch-id', launchId);
    const verifyReceipt = () => verifyWith('--pre-crash-receipt', preCrashReceipt);
    assert.equal(verifyReceipt(), verify(launchProof.launchId));
    write(preCrashReceipt, JSON.stringify({ result: { ...launchProof, sequence: metadata.sequence + 1 } }));
    assert.throws(verifyReceipt, error => error.status === 1 && /does not match the signed offer/.test(error.stderr));
    write(preCrashReceipt, JSON.stringify({ result: { ...launchProof, bootId: null } }));
    assert.throws(verifyReceipt, error => error.status === 1 && /Invalid pre-crash boot ID/.test(error.stderr));
    write(preCrashReceipt, JSON.stringify({ result: { ...launchProof, launchId: '4'.repeat(32) } }));
    assert.throws(verifyReceipt, error => error.status === 1 && /same-boot launch/.test(error.stderr));
    write(preCrashReceipt, launchProofResponse);
    assert.throws(() => verifyWith('--pre-crash-receipt', preCrashReceipt, '--boot-id', launchProof.bootId),
        error => error.status === 2 && /receipt or both manual identifiers/.test(error.stderr));
    assert.deepEqual(JSON.parse(verify(launchProof.launchId)), {
        sameBootRollbackVerified: true, sequence: metadata.sequence,
        rendererExitVerified: true, rendererExitVerifiedBeforeCleanupTerminate: true,
        waitingScreenRecheckedAfterExitProof: true,
    });
    assert.throws(() => verify('4'.repeat(32)), error => error.status === 1 &&
        /does not match the observed same-boot launch/.test(error.stderr));
    for (const replacement of ['"rendererExitVerifiedBeforeCleanupTerminate":false,', '']) {
        write(receipt, transcript.replace('"rendererExitVerifiedBeforeCleanupTerminate":true,', replacement));
        assert.throws(() => verify(rollbackEvidence.launchId), error => error.status === 1 &&
            /had already exited before its cleanup request/.test(error.stderr));
    }
    write(receipt, transcript.replace('"rendererExitVerified":true',
        '"rendererExitVerified":false,"rendererExitVerified":true'));
    assert.throws(() => verify(rollbackEvidence.launchId), error => error.status === 1 &&
        /duplicate JSON field/.test(error.stderr));
    write(receipt, transcript.replace('"observationMs":8', '"observationMs":0'));
    assert.throws(() => verify(rollbackEvidence.launchId), error => error.status === 1 &&
        /Invalid observation window duration/.test(error.stderr));

    const recoveryBootId = '5b1242ef-2a6e-4ba3-9a92-92fabe7e3151';
    const gatePath = join(dir, 'gate.json');
    const gate = { maintenanceApplied: true, aliasRemoved: true, bootId: recoveryBootId,
        launchId: launchProof.launchId, sequenceFloor: metadata.sequence,
        nativeConfig: '/private/discovery/system-manager.json' };
    const evidence = { ...rollbackEvidence, recoveryBootId,
        rendererExitVerifiedBeforeCleanupTerminate: false };
    const verifyColdBoot = (bootId = recoveryBootId) => verifyWith(
        '--pre-crash-receipt', preCrashReceipt,
        '--cold-maintenance-gate', gatePath, '--recovery-boot-id', bootId);
    const verifyUnpinnedColdBoot = () => verifyWith(
        '--boot-id', launchProof.bootId, '--launch-id', launchProof.launchId,
        '--cold-maintenance-gate', gatePath, '--recovery-boot-id', recoveryBootId);
    write(gatePath, JSON.stringify(gate));
    write(receipt, JSON.stringify({ result: { ...completed, rollbackEvidence: evidence } }));
    assert.deepEqual(JSON.parse(verifyColdBoot()), {
        coldBootReceiptsMatch: true, sequence: metadata.sequence,
        waitingScreenRecheckedAfterExitProof: true, rendererExitVerified: true,
    });
    assert.throws(() => verifyColdBoot(launchProof.bootId), error => error.status === 1 &&
        /Expected an independently recorded new boot ID/.test(error.stderr));
    write(gatePath, JSON.stringify({ ...gate, aliasRemoved: false }));
    assert.equal(JSON.parse(verifyColdBoot()).coldBootReceiptsMatch, true);
    for (const aliasRemoved of [undefined, 0, 'false']) {
        write(gatePath, JSON.stringify({ ...gate, aliasRemoved }));
        assert.throws(verifyColdBoot, error => error.status === 1 && /Missing maintenance gate/.test(error.stderr));
    }
    write(gatePath, JSON.stringify({ ...gate, sequenceFloor: metadata.sequence + 1 }));
    assert.throws(verifyColdBoot, error => error.status === 1 && /does not match the recorded trial/.test(error.stderr));
    write(gatePath, JSON.stringify(gate));
    const unpinned = { ...evidence, rendererExitVerified: false, previousBootEnded: true };
    write(receipt, JSON.stringify({ result: { ...completed, rollbackEvidence: unpinned } }));
    assert.throws(verifyColdBoot, error => error.status === 1 && /Missing cold-boot exit/.test(error.stderr));
    assert.equal(JSON.parse(verifyUnpinnedColdBoot()).rendererExitVerified, false);
    write(receipt, JSON.stringify({ result: { ...completed,
        rollbackEvidence: { ...unpinned, previousBootEnded: false } } }));
    assert.throws(verifyUnpinnedColdBoot, error => error.status === 1 && /Missing cold-boot exit/.test(error.stderr));
    write(receipt, JSON.stringify({ result: { ...completed,
        rollbackEvidence: { ...evidence, waitingScreenRecheckedAfterExitProof: false } } }));
    assert.throws(verifyColdBoot, error => error.status === 1 && /Missing cold-boot exit/.test(error.stderr));

    await assert.rejects(command('run'), error => /sequence floor/.test(error.stdout));
    await assert.rejects(command('launch-proof'), error => /No confirmed Startup launch/.test(error.stdout));
    change({ phase: 'rollback', floor: metadata.sequence, launch: { fixture: true } });
    assert.match(await command('rollback'), /"state":"baseline-restored"/);
    assert.deepEqual(calls, ['rollback', 'run', 'rollback']);
});
