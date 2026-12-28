import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { EventEmitter, once } from 'node:events';
import fs from 'node:fs';
import { createServer } from 'node:http';
import { createRequire } from 'node:module';
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { runInNewContext } from 'node:vm';
import robot from '../../robot/startup-launcher/stock-startup-ota.js';
import stockProcess from '../../robot/startup-launcher/stock-startup-process.js';
import observer from '../../robot/startup-launcher/ssm-startup-health-observer.js';
import owner from '../../robot/startup-launcher/ssm-startup-waiting-rollback-ipc.js';
import ownerSocket from '../../robot/startup-launcher/ssm-startup-owner-socket.js';
import supervisor from '../../robot/startup-launcher/stock-startup-supervisor.js';
import waitingHook from '../../robot/startup-launcher/stock-startup-waiting-hook.js';
import waitingRecovery from '../../robot/startup-launcher/stock-startup-waiting-recovery.js';
import skillLaunch from '../../robot/startup-launcher/stock-startup-skill-launch.js';
import registration from '../../robot/startup-launcher/stock-startup-registration.js';
import fence from '../../robot/startup-launcher/stock-startup-registry-fence.js';
import stockDispatch from '../../robot/startup-launcher/stock-startup-ssm-dispatch.js';
import { prepareStockStartupApproval } from '../../scripts/bootstrap/prepare-stock-startup-ota.mjs';

const sha256 = (bytes) => createHash('sha256').update(bytes).digest('hex');
const device = '123456789012345678901234567890ab';
const boot = '11111111-1111-4111-8111-111111111111';
const profile = 'ssm-3.8.3-int-developer';
const now = 1800000000000;
const python = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');
const builder = fileURLToPath(new URL('../../scripts/bootstrap/build-startup-ota-lab.py', import.meta.url));
const materializer = fileURLToPath(new URL('../../scripts/bootstrap/materialize-startup-ota-lab.py', import.meta.url));

function scratch() { return mkdtempSync(join(realpathSync.native(tmpdir()), 'openjibo-stock-ota-test-')); }
function fixture() {
    const dir = scratch();
    try {
        const zip = join(dir, 'lab.zip');
        execFileSync(python, ['-I', '-B', builder, zip], { timeout: 20000 });
        const packageAt = (version) => execFileSync(python, ['-I', '-B', '-c',
            'import sys,zipfile; sys.stdout.buffer.write(zipfile.ZipFile(sys.argv[1]).read(sys.argv[2]))',
            zip, 'openjibo-startup-' + version + '.zip'], { timeout: 20000 });
        const baseline = packageAt('0.3.0');
        const candidate = packageAt('0.3.1');
        const result = JSON.parse(execFileSync(python, ['-I', '-B', materializer, 'prepare', dir, '0.3.0'],
            { input: baseline, timeout: 20000 }));
        const baselineFiles = Object.fromEntries(robot.fileNames.map((name) =>
            [name, readFileSync(join(dir, result.relativeDirectory, name))]));
        const baselineHashes = Object.fromEntries(robot.fileNames.map((name) => [name, sha256(baselineFiles[name])]));
        const publisher = generateKeyPairSync('ed25519');
        const delegation = generateKeyPairSync('rsa', { modulusLength: 2048 });
        const publicKey = Buffer.from(delegation.publicKey.export({ type: 'spki', format: 'pem' }));
        function exportPacket(sequence, changes = {}, invalid = {}) {
            const metadata = Buffer.from(JSON.stringify({
                schema: 'openjibo.startup-ota-lab-offer.v1', channel: 'lab', profile, component: 'openjibo-startup',
                fromVersion: '0.3.0', toVersion: '0.3.1', sequence, expiresAtMs: now + 50000,
                sizeBytes: candidate.length, sha256: sha256(candidate), ...changes,
            }));
            return prepareStockStartupApproval({ device, baselineHashes, delegationKey: delegation.privateKey,
                publisherOffer: { metadata, signature: sign(null, metadata, publisher.privateKey),
                    publicKey: publisher.publicKey, optedIn: true, converted: true, profile,
                    installedVersion: '0.3.0', confirmedSequence: 0, nowMs: now, packageBytes: candidate, ...invalid } });
        }
        assert.throws(() => exportPacket(1, {}, { signature: Buffer.alloc(64) }), /publisher offer was refused/);
        assert.throws(() => exportPacket(1, {}, { packageBytes: baseline }), /publisher offer was refused/);
        assert.throws(() => exportPacket(1, { expiresAtMs: now }), /publisher offer was refused/);
        assert.throws(() => exportPacket(1, {}, { converted: false }), /publisher offer was refused/);
        return { publicKey, baselineFiles, baselineHashes, packets: [exportPacket(11), exportPacket(12)] };
    } finally { rmSync(dir, { recursive: true, force: true }); }
}

function loadFixture() {
    if (!process.env.OPENJIBO_STOCK_OTA_FIXTURE) return fixture();
    return JSON.parse(readFileSync(process.env.OPENJIBO_STOCK_OTA_FIXTURE, 'utf8'), (_, value) =>
        value?.type === 'Buffer' ? Buffer.from(value.data) : value);
}

if (process.argv[2] === '--fixture-only') {
    process.stdout.write(JSON.stringify(fixture()));
} else {
    const fixtureData = loadFixture();
    test('detached publisher check delegates the exact candidate and baseline', () => {
        const { metadata, signature, files } = fixtureData.packets[0];
        const approval = JSON.parse(metadata);
        assert.equal(approval.device, device);
        assert.equal(approval.profile, profile);
        assert.equal(approval.sequence, 11);
        assert.equal(signature.length, 256);
        assert.equal(JSON.parse(files['package.json']).version, '0.3.1');
        assert.equal(approval.files['index.html'], sha256(files['index.html']));
    });

    function state(t, config = {}) {
        const root = scratch();
        t.after(() => rmSync(root, { recursive: true, force: true }));
        const options = { root, device, profile, converted: true, optedIn: true, now: () => now,
            publicKey: fixtureData.publicKey, publicKeySha256: sha256(fixtureData.publicKey),
            baselineHashes: fixtureData.baselineHashes, ...config };
        robot.initialize(options, fixtureData.baselineFiles);
        return { root, options, service: robot.open(options), packets: fixtureData.packets };
    }

    const renderer = (launch) => ({ ...launch, systemBootId: launch.bootId, pid: 123, startTicks: '429' });
    const display = (launch) => ({
        skill: { ...launch, initDone: true, rendererVisible: true, isCurrent: () => true },
        waiting: { ...launch, waitingScreenHidden: true, isCurrent: () => Promise.resolve(true) },
    });
    const rollback = ({ invalidatedLaunch: launch, renderer: child }, _, systemBootId = launch.bootId) => ({
        exit: { ...launch, ...child, systemBootId, exitObserved: true },
        waiting: { ...launch, systemBootId, waitingScreenVisible: true,
            isCurrent: () => Promise.resolve(true), isCurrentNow: () => true },
        verifyRegistration: () => () => {},
    });
    const linux = { skip: process.platform !== 'linux' };

    test('registry fence needs a single read-only tmpfs without writable aliases or nested mounts', () => {
        const root = '/run/maintenance registry';
        const ro = String.raw`12 1 0:13 / /run/maintenance\040registry ro,nosuid - tmpfs tmpfs rw`;
        assert.equal(fence.mountIdentity(ro, root, 13), '12:0:13');
        assert.equal(fence.mountIdentity(ro.replace('0:13', '0:269'), root, 1048589), '12:0:269');
        assert.throws(() => fence.mountIdentity(ro, root, 14), /not fenced/);
        assert.throws(() => fence.mountIdentity(ro.replace(' ro,', ' rw,'), root, 13), /not fenced/);
        assert.throws(() => fence.mountIdentity(ro + '\n13 1 0:13 / /writable rw - tmpfs tmpfs rw', root, 13), /not fenced/);
        assert.throws(() => fence.mountIdentity(ro + '\n' +
            String.raw`13 12 0:14 / /run/maintenance\040registry/jibo ro - tmpfs tmpfs rw`, root, 13), /not fenced/);
        assert.throws(() => fence.mountIdentity(ro.replace(' - tmpfs', ' - ext4'), root, 13), /not fenced/);
    });

    test('registry fence binds the listener, running executable and mapped library at acquisition and commit', linux, () => {
        const root = '/lab/fenced';
        const filename = root + '/system-manager.json';
        const manager = '/usr/local/bin/jibo-system-manager';
        const library = '/usr/local/lib/libJiboSystemManager.so';
        const digest = text => sha256(Buffer.from(text));
        const read = createRequire(import.meta.url);
        const module = { exports: {} };
        const file = (ino, content) => ({
            ino, dev: 2049, ctime: 1, size: content.length, nlink: 1, isFile: () => true,
        });
        const configBytes = JSON.stringify({ WebCore: { serverPort: 8585 },
            SystemManager: { skill: { path: { devs: [root + '/developer'], jibo: [root + '/jibo'] } } } });
        const managerInfo = file(18, 'manager');
        const rootInfo = { dev: 13, ino: 2, uid: 0, mode: 0o700, isDirectory: () => true };
        const status = new Map([
            ['/', rootInfo], ['/proc/42/root', rootInfo], [root, rootInfo],
            [root + '/jibo', rootInfo], [root + '/developer', rootInfo],
            [filename, { ...file(4, configBytes), dev: 13 }], [manager, managerInfo],
            [library, file(19, 'library')], ['/proc/42/exe', managerInfo],
        ]);
        const libraryMapping = '1000-2000 r-xp 00000000 08:01 19 ' + library;
        const readonly = '12 1 0:13 / ' + root + ' ro,nosuid - tmpfs tmpfs rw\n';
        const limited = ['CapInh', 'CapPrm', 'CapEff', 'CapBnd', 'CapAmb']
            .map(name => name + ':\t0000000000000000').join('\n') + '\nNoNewPrivs:\t1\n';
        const bytes = new Map([
            ['/proc/self/mountinfo', readonly], [filename, configBytes],
            ['/proc/self/status', limited], ['/proc/42/status', limited],
            [manager, 'manager'], [library, 'library'], ['/proc/42/maps', libraryMapping],
            ['/proc/42/cmdline', [manager, '-c', filename, '--daemon', ''].join('\0')],
            ['/proc/net/tcp', '0: 0100007F:2189 00000000:0000 0A 0 0 0 0 0 401\n'],
        ]);
        const links = new Map([
            ['/proc/42/exe', manager], ['/proc/42/fd/4', 'socket:[401]'],
            ['/proc/self/ns/mnt', 'mnt:[1]'], ['/proc/42/ns/mnt', 'mnt:[1]'],
            ['/proc/self/ns/net', 'net:[2]'], ['/proc/42/ns/net', 'net:[2]'],
        ]);
        const directories = new Map([
            ['/', []], ['/proc', ['42']], ['/proc/42/fd', ['4']],
            [root, ['system-manager.json', 'jibo', 'developer']],
            [root + '/jibo', []], [root + '/developer', []],
        ]);
        const get = (map, name) => {
            assert.ok(map.has(name), 'Unexpected fixture path ' + name);
            return map.get(name);
        };
        let switchManagerDuringLookup = false;
        let changeMountDuringHash = false;
        let dropListenerDuringHash = false;
        const fs = {
            realpathSync: path => path, statSync: path => get(status, path),
            lstatSync: path => get(status, path), readdirSync: path => get(directories, path).slice(),
            openSync: path => path, fstatSync: fd => get(status, fd), closeSync() {},
            readlinkSync(path) {
                if (switchManagerDuringLookup && path === '/proc/42/exe') {
                    const replacement = { ...managerInfo, dev: 2050 };
                    status.set(manager, replacement);
                    status.set(path, replacement);
                }
                return get(links, path);
            },
            readFileSync(path, encoding) {
                if (dropListenerDuringHash && path === library) {
                    bytes.set('/proc/net/tcp', '');
                }
                if (changeMountDuringHash && path === library) {
                    bytes.set('/proc/self/mountinfo', readonly.replace(' ro,', ' rw,'));
                }
                return encoding ? get(bytes, path) : Buffer.from(get(bytes, path));
            },
        };
        runInNewContext(readFileSync(new URL('../../robot/startup-launcher/stock-startup-registry-fence.js',
            import.meta.url), 'utf8'), {
            module, process: { getuid: () => 0 },
            require(name) {
                if (name === 'fs') return fs;
                if (name === './stock-startup-process.js') {
                    return { currentBootId: () => boot, pin: (_, pid) => ({ bootId: boot, pid, startTicks: '1' }) };
                }
                return read(name);
            },
        });
        const { hold } = module.exports;
        const config = { registryFenceRoot: root, systemManagerPort: 8585,
            registryFenceNativeHashes: { manager: digest('manager'), library: digest('library') } };
        const finalCheck = hold(config);
        assert.doesNotThrow(finalCheck);
        for (const [map, key, replacement] of [
            [status, '/proc/42/exe', { ...managerInfo, dev: 2050 }],
            [bytes, manager, 'MANAGER'],
            [bytes, library, 'LIBRARY'],
            [bytes, '/proc/42/maps', libraryMapping.replace('08:01', '08:02')],
            [links, '/proc/42/fd/4', 'socket:[402]'],
            [links, '/proc/42/ns/mnt', 'mnt:[3]'],
            [status, root, { ...rootInfo, dev: 14 }],
            [directories, root + '/developer', ['late-skill']],
            [bytes, '/proc/self/mountinfo', readonly.replace(' ro,', ' rw,')],
            [bytes, '/proc/self/status', limited.replace('NoNewPrivs:\t1', 'NoNewPrivs:\t0')],
            [bytes, '/proc/42/status', limited.replace('CapBnd:\t0000000000000000', 'CapBnd:\t0000000000200000')],
        ]) {
            const original = map.get(key);
            map.set(key, replacement);
            assert.throws(() => hold(config), /not fenced/);
            assert.throws(finalCheck, /not fenced/);
            map.set(key, original);
        }
        assert.doesNotThrow(finalCheck);
        const legacyStatus = limited.split('\n')
            .filter(line => !line.startsWith('NoNewPrivs:') && !line.startsWith('CapAmb:')).join('\n');
        bytes.set('/proc/self/status', legacyStatus);
        assert.throws(() => module.exports.prepare(config), /not fenced/);
        bytes.set('/proc/self/status', limited);
        bytes.set('/proc/42/status', legacyStatus);
        assert.throws(() => hold(config), /not fenced/);
        assert.throws(finalCheck, /not fenced/);
        bytes.set('/proc/42/status', limited);
        changeMountDuringHash = true;
        assert.throws(finalCheck, /not fenced/);
        assert.throws(() => hold(config), /not fenced/);
        changeMountDuringHash = false;
        bytes.set('/proc/self/mountinfo', readonly);
        assert.doesNotThrow(finalCheck);
        const originalListener = bytes.get('/proc/net/tcp');
        dropListenerDuringHash = true;
        assert.throws(finalCheck, /not fenced/);
        dropListenerDuringHash = false;
        bytes.set('/proc/net/tcp', originalListener.replace('401', '402'));
        links.set('/proc/42/fd/4', 'socket:[402]');
        assert.throws(finalCheck, /not fenced/);
        assert.doesNotThrow(() => hold(config));
        bytes.set('/proc/net/tcp', originalListener);
        links.set('/proc/42/fd/4', 'socket:[401]');
        const emulator = '/fixture/qemu-arm';
        const guestMapping = '\n2000-3000 r-xp 00000000 08:01 18 ' + manager;
        const emulated = { ...config, registryFenceFixtureEmulator: { path: emulator, sha256: digest('emulator') } };
        bytes.set('/proc/42/cmdline', [emulator, manager, manager, '-c', filename, '--daemon', ''].join('\0'));
        bytes.set('/proc/42/exe', 'emulator');
        links.set('/proc/42/exe', emulator);
        status.set('/proc/42/exe', file(20, 'emulator'));
        assert.throws(() => hold(config), /not fenced/);
        assert.throws(() => hold(emulated), /not fenced/);
        bytes.set('/proc/42/maps', libraryMapping + guestMapping);
        const recheckEmulated = hold(emulated);
        assert.doesNotThrow(recheckEmulated);
        bytes.set('/proc/42/exe', 'EMULATOR');
        assert.throws(() => hold(emulated), /not fenced/);
        assert.throws(recheckEmulated, /not fenced/);
        bytes.set('/proc/42/cmdline', [manager, '-c', filename, '--daemon', ''].join('\0'));
        links.set('/proc/42/exe', manager);
        status.set('/proc/42/exe', managerInfo);
        bytes.set('/proc/42/maps', libraryMapping);
        switchManagerDuringLookup = true;
        assert.throws(() => hold(config), /not fenced/);
    });

    test('a second supervisor cannot mutate the journal and a killed writer releases the lock', linux, async (t) => {
        const { options, root, packets } = state(t);
        const journal = join(root, 'ota-state.json');
        const before = readFileSync(journal);
        const source = fileURLToPath(new URL('../../robot/startup-launcher/stock-startup-supervisor.js', import.meta.url));
        const child = spawn(process.execPath, ['-e', `
            const options = JSON.parse(process.argv[2], (_, value) =>
                value?.type === 'Buffer' ? Buffer.from(value.data) : value);
            require(process.argv[1]).open(options, {}, 2000).recover(() => new Promise(() => {
                setInterval(() => {}, 1000);
                process.send('locked');
            })).catch(error => { console.error(error); process.exit(1); });
        `, source, JSON.stringify(options)], { stdio: ['ignore', 'ignore', 'inherit', 'ipc'] });
        const closed = once(child, 'exit');
        const contender = supervisor.open(options, {}, 2000);
        try {
            await Promise.race([
                once(child, 'message').then(([message]) => assert.equal(message, 'locked')),
                closed.then(() => assert.fail('The writer exited before locking the journal')),
            ]);
            await assert.rejects(contender.recover(), /already active/);
            await assert.rejects(contender.run(packets[0]), /already active/);
            assert.equal(robot.open(options).verifySkillLaunch(join(root, 'baseline'), boot), 'baseline');
            assert.deepEqual(readFileSync(journal), before);
        } finally {
            if (child.exitCode === null && child.signalCode === null) child.kill('SIGKILL');
            await closed;
        }
        assert.equal((await contender.recover()).state, 'baseline');
        await assert.rejects(contender.recover(() => { throw new Error('dispatch failed'); }), /dispatch failed/);
        assert.equal((await contender.recover()).state, 'baseline');
        assert.deepEqual(readFileSync(journal), before);
    });

    test('refuses a symlink in the writer lock slot without touching the journal', linux, async (t) => {
        const { options, root } = state(t);
        const lock = join(root, '.writer.lock');
        const journal = join(root, 'ota-state.json');
        const before = readFileSync(journal);
        unlinkSync(lock);
        symlinkSync(journal, lock);
        await assert.rejects(supervisor.open(options, {}, 2000).recover(), { code: 'ELOOP' });
        assert.deepEqual(readFileSync(journal), before);
    });

    test('waiting-process recovery without a registry adapter keeps the journal pending', linux, async (t) => {
        const { root, service, options, packets } = state(t);
        assert.notEqual(stockProcess.currentBootId(), boot);
        await assert.rejects(waitingRecovery.open({ socketDirectory: root, timeoutMs: 2000, ota: options }).run(packets[0]),
            /registration is unavailable/);
        assert.equal(service.selection().state, 'baseline');
        const launch = service.begin(packets[0], boot);
        service.pinRenderer(launch, renderer(launch));

        const recovering = waitingRecovery.start({ socketDirectory: root, timeoutMs: 2000, ota: options });
        await new Promise(setImmediate);
        const url = 'file:///fixture/waiting/index.html';
        let shown = 0;
        const waiting = Object.assign(new EventEmitter(), {
            isVisible: () => shown > 0,
            show() { shown++; this.emit('show'); },
            webContents: Object.assign(new EventEmitter(), {
                getURL: () => url, isLoadingMainFrame: () => false, isCrashed: () => false,
            }),
        });
        waitingHook.registerWaitingWindow(() => waiting, url);
        waitingHook.showInitialWaitingWindow(waiting);
        assert.equal(shown, 0);
        assert.equal((await recovering).state, 'rollback-pending');
        assert.equal(shown, 1);
        assert.equal(robot.open(options).selection().state, 'rollback-pending');
        assert.throws(() => service.begin(packets[0], stockProcess.currentBootId()), /Restore and verify the baseline/);
    });

    test('confirms a pinned renderer and both current observations, then revalidates after reopen', linux, async (t) => {
        const { service, options, packets } = state(t);
        const result = await service.runTrial(packets[0], boot, {
            activate(launch, pin) {
                pin(renderer(launch));
                const ipcMain = new EventEmitter();
                const contents = Object.assign(new EventEmitter(), {
                    getURL: () => pathToFileURL(join(launch.loadedDirectory, 'index.html')).href,
                    isCrashed: () => false,
                    isLoadingMainFrame: () => false,
                });
                const waiting = Object.assign(new EventEmitter(), { visible: true, isVisible() { return this.visible; } });
                const skill = { webContents: contents, visible: false, isVisible() { return this.visible; } };
                const options = { expected: launch, ipcMain, getSkillWindow: () => skill,
                    getWaitingWindow: () => waiting, timeoutMs: 800 };
                const ready = new Promise((resolve) => t.after(observer.observeStartupSkill(options, resolve)));
                const hidden = new Promise((resolve) => t.after(observer.observeStartupWaiting(options, resolve)));
                ipcMain.emit('init-done', { sender: contents });
                waiting.visible = false;
                waiting.emit('hide');
                skill.visible = true;
                return Promise.all([ready, hidden]).then(([skill, waiting]) => ({ skill, waiting }));
            },
            restore() { assert.fail('healthy trial must not request a rollback'); },
        }, 1000);
        assert.equal(result.state, 'confirmed');
        assert.deepEqual(robot.open({ ...options, now: () => now + 60000 }).selection(), result);
        assert.throws(() => service.begin(packets[0], boot), /baseline/);
        writeFileSync(join(result.directory, 'startup.js'), 'drift');
        assert.equal(robot.open(options).selection().state, 'rollback-pending');
    });

    test('skill host reopens only the exact confirmed release without a trial socket', linux, async (t) => {
        const { root, service, options, packets } = state(t);
        const baselineIndex = join(root, 'baseline', 'index.html');
        assert.equal(skillLaunch.forSkillHost(options, baselineIndex, 1000), null);
        let indexPath;
        const currentBoot = stockProcess.currentBootId();
        assert.notEqual(currentBoot, boot);
        const confirmed = await service.runTrial(packets[0], boot, {
            activate(launch, pin) {
                indexPath = join(launch.loadedDirectory, 'index.html');
                assert.throws(() => skillLaunch.forSkillHost(options, indexPath, 1000), /not selected for this boot/);
                assert.equal(service.verifySkillLaunch(launch.loadedDirectory, boot), 'trial');
                assert.throws(() => skillLaunch.forSkillHost(options, baselineIndex, 1000), /Baseline Startup is not selected/);
                pin(renderer(launch));
                return display(launch);
            },
            restore: () => assert.fail('trial must confirm in the fixture'),
        }, 1000);
        assert.equal(confirmed.state, 'confirmed');
        assert.equal(skillLaunch.forSkillHost({ ...options, now: () => now + 60000 }, indexPath, 1000), null);
        assert.throws(() => skillLaunch.forSkillHost(options, join(root, 'b'.repeat(32), 'skill', 'index.html'), 1000),
            /not selected for this boot/);
        const aliases = scratch();
        t.after(() => rmSync(aliases, { recursive: true, force: true }));
        const alias = join(aliases, 'index.html');
        assert.equal(skillLaunch.forSkillHost(options, alias, 1000), null);
        symlinkSync(indexPath, alias);
        assert.throws(() => skillLaunch.forSkillHost(options, alias, 1000), /exact managed Startup index path/);
        const journal = join(root, 'ota-state.json');
        const before = readFileSync(journal);
        writeFileSync(join(confirmed.directory, 'startup.js'), 'drift');
        assert.throws(() => skillLaunch.forSkillHost(options, indexPath, 1000));
        assert.deepEqual(readFileSync(journal), before);
        assert.equal(service.selection().state, 'rollback-pending');
        assert.equal(skillLaunch.forSkillHost(options, baselineIndex, 1000), null);
    });

    test('waiting startup dispatches a confirmed release once through stock SSM after exact registration', linux, async (t) => {
        const { root, service, options, packets } = state(t);
        const confirmed = await service.runTrial(packets[0], boot, {
            activate(launch, pin) { pin(renderer(launch)); return display(launch); },
            restore: () => assert.fail('trial must confirm in the fixture'),
        }, 1000);
        const stockRecord = { name: 'openjibo-startup', path: confirmed.directory, version: '0.3.1', running: false };
        const developerSkillRoot = join(root, 'developer');
        mkdirSync(developerSkillRoot);
        const alias = registration.location(developerSkillRoot);
        symlinkSync(confirmed.directory, alias);
        const cases = [
            { records: [{ ...stockRecord, path: stockRecord.path + '/' }], launch: true },
            { records: [{ ...stockRecord, path: alias }], launch: true, developerSkillRoot },
            { records: [stockRecord], rejected: true },
            { records: [stockRecord], dropped: true },
            { records: [{ ...stockRecord, path: join(root, 'other') }] },
            { records: [{ ...stockRecord, path: stockRecord.path + '/..' }] },
            { records: [stockRecord, stockRecord] },
            { records: [stockRecord, { name: 'other', running: true }] },
            { records: [stockRecord], drift: true },
        ];
        for (const scenario of cases) {
            const calls = [];
            const server = createServer(async (request, response) => {
                calls.push(request.method + ' ' + request.url);
                if (request.method === 'GET') {
                    if (scenario.drift) writeFileSync(join(confirmed.directory, 'startup.js'), 'altered');
                    response.end(JSON.stringify({ skills: scenario.records }));
                } else {
                    const chunks = [];
                    for await (const chunk of request) chunks.push(chunk);
                    calls.push(request.headers['content-type'], Buffer.concat(chunks).toString());
                    if (scenario.dropped) response.destroy();
                    else response.end(scenario.rejected ? '{"Status":"ERROR"}' : '{"Status":"OK"}');
                }
            });
            server.listen(0, '127.0.0.1');
            await once(server, 'listening');
            try {
                const url = 'file:///fixture/stock-waiting/index.html';
                let visible = false;
                const window = Object.assign(new EventEmitter(), {
                    isVisible: () => visible,
                    show() { visible = true; this.emit('show'); },
                    webContents: Object.assign(new EventEmitter(), {
                        getURL: () => url, isLoadingMainFrame: () => false, isCrashed: () => false,
                    }),
                });
                waitingHook.registerWaitingWindow(() => window, url);
                const starting = waitingRecovery.start({ socketDirectory: root, timeoutMs: 1000,
                    ota: options, skillsServicePort: server.address().port, developerSkillRoot: scenario.developerSkillRoot });
                await new Promise(setImmediate);
                assert.deepEqual(calls, []);
                waitingHook.showInitialWaitingWindow(window);
                if (scenario.launch || scenario.rejected || scenario.dropped) {
                    if (scenario.rejected) await assert.rejects(starting, /did not acknowledge/);
                    else if (scenario.dropped) await assert.rejects(starting, { code: 'ECONNRESET' });
                    else assert.deepEqual(await starting, { ...confirmed, launchAcknowledged: true });
                    assert.deepEqual(calls, ['GET /skill/list', 'POST /launch-dev', 'text/plain', '{"command":"openjibo-startup"}']);
                } else {
                    await assert.rejects(starting);
                    assert.deepEqual(calls, ['GET /skill/list']);
                }
            } finally { await new Promise((resolve) => server.close(resolve)); }
        }
    });

    test('staged Startup registers through the stock refresh route and preserves other entries', linux, async (t) => {
        const { service, options, packets } = state(t);
        const developerSkillRoot = scratch();
        t.after(() => rmSync(developerSkillRoot, { recursive: true, force: true }));
        const alias = join(developerSkillRoot, 'openjibo-startup-ota');
        const currentBoot = stockProcess.currentBootId();
        const launch = service.begin(packets[0], currentBoot);
        const other = { name: 'other-skill', running: false, path: '/fixture/other', version: '1.0.0' };
        let records = [other];
        const calls = [];
        let launched;
        const dispatched = new Promise((resolve) => { launched = resolve; });
        const server = createServer(async (request, response) => {
            calls.push(request.method + ' ' + request.url);
            if (request.url === '/skill/list') response.end(JSON.stringify({ skills: records }));
            else if (request.url === '/skill/refresh') {
                const manifest = JSON.parse(readFileSync(join(alias, 'package.json'), 'utf8'));
                records = [other, { name: manifest.name, version: manifest.version, path: alias + '/', running: false }];
                response.writeHead(204).end();
            } else {
                const chunks = [];
                for await (const chunk of request) chunks.push(chunk);
                calls.push(Buffer.concat(chunks).toString());
                const index = registration.resolveIndex(options, developerSkillRoot, join(alias, 'index.html'));
                const descriptor = skillLaunch.forSkillHost(options, index, 1000);
                const peer = await ownerSocket.connect(descriptor.address, 1000);
                t.after(() => peer.close());
                response.end('{"Status":"OK"}');
                launched();
            }
        });
        server.listen(0, '127.0.0.1');
        await once(server, 'listening');
        t.after(() => new Promise((resolve) => server.close(resolve)));
        const config = { ota: options, developerSkillRoot, timeoutMs: 1000,
            skillsServicePort: server.address().port, systemManagerPort: server.address().port };
        mkdirSync(alias);
        await assert.rejects(stockDispatch.launchTrial(config, launch, { cancelled: false }), /belongs to another entry/);
        assert.deepEqual(calls, ['GET /skill/list']);
        rmSync(alias, { recursive: true });
        calls.length = 0;
        const abort = new AbortController();
        t.after(() => abort.abort());
        const peer = await stockDispatch.createTrialLauncher(config)({ ...launch, systemBootId: currentBoot },
            { signal: abort.signal, get cancelled() { return abort.signal.aborted; } });
        assert.equal(peer.connected, true);
        await dispatched;
        assert.deepEqual(calls, ['GET /skill/list', 'POST /skill/refresh', 'GET /skill/list', 'POST /launch-dev',
            '{"command":"openjibo-startup"}']);
        assert.equal(records[0], other);
        assert.equal(registration.resolveIndex(options, developerSkillRoot, join(alias, 'index.html')),
            join(launch.loadedDirectory, 'index.html'));
        assert.throws(() => registration.remove(developerSkillRoot, join(developerSkillRoot, 'other')), /different target/);
        assert.equal(registration.remove(developerSkillRoot, launch.loadedDirectory), true);
        assert.equal(registration.remove(developerSkillRoot, launch.loadedDirectory), false);
        abort.abort();
    });

    test('stock alias retirement preserves a replacement that arrives at the move boundary', linux, (t) => {
        const root = scratch();
        t.after(() => rmSync(root, { recursive: true, force: true }));
        const alias = registration.location(root);
        const trial = join(root, 'trial');
        const replacement = join(root, 'replacement');
        symlinkSync(trial, alias);
        const originalRename = fs.renameSync;
        fs.renameSync = function (from, to) {
            if (from === alias) {
                unlinkSync(alias);
                symlinkSync(replacement, alias);
            }
            originalRename(from, to);
        };
        try {
            assert.throws(() => registration.retireBeforeAdmission(root, trial), /changed during retirement/);
        } finally {
            fs.renameSync = originalRename;
        }
        assert.equal(fs.readlinkSync(alias), replacement);
        assert.deepEqual(fs.readdirSync(root), ['openjibo-startup-ota']);
    });

    test('stock alias retirement resumes an interrupted move before admission', linux, (t) => {
        const root = scratch();
        t.after(() => rmSync(root, { recursive: true, force: true }));
        const holding = join(root, '.openjibo-startup-ota-retiring');
        mkdirSync(holding, { mode: 0o700 });
        const trial = join(root, 'trial');
        symlinkSync(trial, join(holding, 'entry'));
        assert.equal(registration.retireBeforeAdmission(root, trial), true);
        assert.deepEqual(fs.readdirSync(root), []);
    });

    test('stock rollback leaves a live trial and replacement alone until independent cleanup', linux, async (t) => {
        const { root, service, options, packets } = state(t);
        const developerSkillRoot = scratch();
        t.after(() => rmSync(developerSkillRoot, { recursive: true, force: true }));
        const launch = service.begin(packets[0], stockProcess.currentBootId());
        const child = spawn(process.execPath, ['-e', 'process.stdin.resume(); process.stdout.write("ready");'],
            { stdio: ['pipe', 'pipe', 'inherit'] });
        const exited = once(child, 'exit');
        t.after(async () => {
            if (child.exitCode === null && child.signalCode === null) child.kill();
            await exited;
        });
        await once(child.stdout, 'data');
        service.pinRenderer(launch, stockProcess.pin(launch, child.pid));
        const alias = registration.publish(options, developerSkillRoot, launch.loadedDirectory);
        const original = { name: 'openjibo-startup', path: alias + '/', version: '0.3.1', running: true };
        let skills = [original];
        let visible = true;
        let hideDuringList = false;
        let loseFenceDuringList = false;
        let loseFenceBeforeCommit = false;
        let expireBeforeCommit = false;
        let hideBeforeCommit = false;
        let fenceHeld = true;
        const url = 'file:///fixture/stock-waiting/index.html';
        const window = Object.assign(new EventEmitter(), {
            isVisible: () => visible,
            webContents: Object.assign(new EventEmitter(), {
                getURL: () => url, isLoadingMainFrame: () => false, isCrashed: () => false,
            }),
        });
        waitingHook.registerWaitingWindow(() => window, url);
        const calls = [];
        const server = createServer((request, response) => {
            calls.push(request.method + ' ' + request.url);
            if (request.method !== 'GET' || request.url !== '/skill/list') {
                response.writeHead(404).end();
                return;
            }
            if (loseFenceDuringList) fenceHeld = false;
            if (hideDuringList) {
                visible = false;
                window.emit('hide');
            }
            response.end(JSON.stringify({ skills }));
        });
        server.listen(0, '127.0.0.1');
        await once(server, 'listening');
        t.after(() => new Promise((resolve) => server.close(resolve)));
        const port = server.address().port;
        const controller = waitingRecovery.open({ ota: options, developerSkillRoot, socketDirectory: root,
            timeoutMs: 500, skillsServicePort: port, systemManagerPort: port, terminateStoppedStartup: true });

        assert.equal((await controller.recover()).state, 'rollback-pending');
        assert.equal(child.exitCode, null);
        assert.equal(child.signalCode, null);
        assert.deepEqual(calls, []);
        child.kill('SIGKILL');
        await exited;

        assert.equal((await controller.recover()).state, 'rollback-pending');
        assert.deepEqual(calls, []);
        t.mock.method(fence, 'hold', () => {
            let checks = 0;
            return () => {
                checks++;
                assert.equal(fenceHeld && !(loseFenceBeforeCommit && checks > 1), true);
                if (hideBeforeCommit && checks > 1) {
                    visible = false;
                    window.emit('hide');
                }
                if (expireBeforeCommit && checks > 1) {
                    Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 550);
                }
            };
        });
        // The original can disappear while SSM still holds its old running record.
        assert.equal((await controller.recover()).state, 'rollback-pending');
        skills = [{ ...original, path: '/fixture/replacement' }];
        assert.equal((await controller.recover()).state, 'rollback-pending');
        skills = [{ ...original, running: false }];
        assert.equal((await controller.recover()).state, 'rollback-pending');
        // A list with no Startup is insufficient: stock can still discover the alias.
        skills = [];
        assert.equal((await controller.recover()).state, 'rollback-pending');
        assert.equal(JSON.parse(readFileSync(join(alias, 'package.json'))).name, 'openjibo-startup');

        // Model cleanup by the service owner while launch admission is quiesced.
        assert.equal(registration.remove(developerSkillRoot, launch.loadedDirectory), true);
        skills = [{ ...original, path: '/fixture/replacement' }];
        assert.equal((await controller.recover()).state, 'rollback-pending');
        skills = [{ name: 'independent-skill', running: false }];
        assert.equal((await controller.recover()).state, 'rollback-pending');
        skills = [];
        hideDuringList = true;
        assert.equal((await controller.recover()).state, 'rollback-pending');

        hideDuringList = false;
        visible = true;
        loseFenceDuringList = true;
        assert.equal((await controller.recover()).state, 'rollback-pending');
        loseFenceDuringList = false;
        fenceHeld = true;
        loseFenceBeforeCommit = true;
        assert.equal((await controller.recover()).state, 'rollback-pending');
        loseFenceBeforeCommit = false;
        hideBeforeCommit = true;
        assert.equal((await controller.recover()).state, 'rollback-pending');
        hideBeforeCommit = false;
        visible = true;
        expireBeforeCommit = true;
        assert.equal((await controller.recover()).state, 'rollback-pending');
        expireBeforeCommit = false;
        const holding = join(developerSkillRoot, '.openjibo-startup-ota-retiring');
        mkdirSync(holding, { mode: 0o700 });
        symlinkSync(launch.loadedDirectory, join(holding, 'entry'));
        assert.equal(registration.isAbsent(developerSkillRoot), true);
        assert.equal((await controller.recover()).state, 'rollback-pending');
        assert.equal(fs.readlinkSync(join(holding, 'entry')), launch.loadedDirectory);
        assert.equal(registration.retireBeforeAdmission(developerSkillRoot, launch.loadedDirectory), true);
        const outcome = await controller.recover();
        assert.equal(outcome.state, 'baseline-restored');
        assert.equal(outcome.rollbackEvidence.rendererExitVerified, true);
        assert.equal(outcome.rollbackEvidence.rendererExitVerifiedBeforeCleanupTerminate, false);
        assert.equal(outcome.rollbackEvidence.waitingScreenRecheckedAfterExitProof, true);
        assert.deepEqual(calls, Array(13).fill('GET /skill/list'));
        assert.throws(() => readFileSync(join(alias, 'package.json')), { code: 'ENOENT' });
        assert.throws(() => service.begin(packets[0], stockProcess.currentBootId()), /already used/);
    });

    test('attended cold boot recovers an unpinned launch before resuming admission', linux, async (t) => {
        const { root, service, options, packets } = state(t);
        const developerSkillRoot = scratch();
        t.after(() => rmSync(developerSkillRoot, { recursive: true, force: true }));
        const currentBoot = stockProcess.currentBootId();
        const launch = service.begin(packets[0], boot);
        // Publish against the former boot through the fixture, before invalidating the launch.
        const alias = registration.location(developerSkillRoot);
        symlinkSync(launch.loadedDirectory, alias);
        const other = join(developerSkillRoot, 'independent-skill');
        writeFileSync(other, 'keep');
        assert.equal(service.selection().state, 'rollback-pending');
        const journal = join(root, 'ota-state.json');
        const pendingBytes = readFileSync(journal);

        const config = { ota: options, developerSkillRoot, socketDirectory: root, timeoutMs: 2000,
            skillsServicePort: 8779, systemManagerPort: 8585, registryFenceRoot: '/fixture/fenced' };
        t.mock.method(fence, 'prepare', () => '/fixture/fenced/system-manager.json');
        t.mock.method(fence, 'hold', () => () => {});
        assert.equal(service.inMaintenanceBoot(currentBoot), false);
        await assert.rejects(waitingRecovery.open(config).run(packets[1]), /Restore and verify the baseline/);
        await assert.rejects(service.armMaintenance(boot, 'f'.repeat(32)), /exact pending/);
        await service.armMaintenance(boot, launch.launchId);
        await assert.rejects(service.cancelMaintenance('f'.repeat(32)), /does not match/);
        await assert.rejects(service.beforeStartupAdmission(boot, () => assert.fail('same-boot cleanup')), /new boot/);
        const holding = join(developerSkillRoot, '.openjibo-startup-ota-retiring');
        const admission = join(root, 'ota-startup-admission.json');
        const armed = readFileSync(admission);
        mkdirSync(join(holding, 'entry'), { recursive: true });
        writeFileSync(join(holding, 'entry', 'unrelated'), 'keep');
        await assert.rejects(waitingRecovery.cancelMaintenance(config, launch.launchId), /Reconcile the Startup alias/);
        assert.deepEqual(readFileSync(admission), armed);
        assert.equal(readFileSync(join(holding, 'entry', 'unrelated'), 'utf8'), 'keep');
        rmSync(holding, { recursive: true });
        assert.equal(await waitingRecovery.cancelMaintenance(config, launch.launchId)
            .then(receipt => receipt.maintenanceCancelled), true);
        const cancelled = readFileSync(admission);
        mkdirSync(holding);
        await assert.rejects(waitingRecovery.beforeNativeStart(config), /Reconcile the Startup alias/);
        assert.deepEqual(readFileSync(admission), cancelled);
        rmSync(holding, { recursive: true });
        await service.armMaintenance(boot, launch.launchId);

        // The stock start caller must not spawn its manager until this gate resolves.
        // A replacement at the alias path blocks the gate without changing it.
        unlinkSync(alias);
        writeFileSync(alias, 'replacement');
        await assert.rejects(waitingRecovery.beforeNativeStart(config), /belongs to another entry/);
        assert.equal(readFileSync(alias, 'utf8'), 'replacement');
        assert.deepEqual(readFileSync(journal), pendingBytes);
        unlinkSync(alias);
        symlinkSync(launch.loadedDirectory, alias);
        assert.deepEqual(await waitingRecovery.beforeNativeStart(config), {
            maintenanceApplied: true, aliasRemoved: true, bootId: currentBoot,
            launchId: launch.launchId, sequenceFloor: JSON.parse(packets[0].metadata).sequence,
            nativeConfig: '/fixture/fenced/system-manager.json',
        });
        assert.throws(() => readFileSync(join(alias, 'package.json')), { code: 'ENOENT' });
        assert.equal(readFileSync(other, 'utf8'), 'keep');
        assert.deepEqual(readFileSync(journal), pendingBytes);
        assert.deepEqual(await waitingRecovery.beforeNativeStart(config), {
            maintenanceApplied: false, bootId: currentBoot, nativeConfig: '/fixture/fenced/system-manager.json',
        });
        await assert.rejects(waitingRecovery.open(config).run(packets[1]), /Exit fenced maintenance/);

        const requests = [];
        const server = createServer((request, response) => {
            requests.push(request.method + ' ' + request.url);
            response.end(JSON.stringify({ skills: [] }));
        });
        server.listen(0, '127.0.0.1');
        await once(server, 'listening');
        t.after(() => new Promise(resolve => server.close(resolve)));
        const port = server.address().port;
        const confirmedOnly = { ...config, systemManagerPort: undefined };
        await assert.rejects(waitingRecovery.open(confirmedOnly).run(packets[1]), /registration is unavailable/);
        assert.throws(() => waitingRecovery.beforeNativeStart(confirmedOnly), /maintenance requires registration/);
        assert.throws(() => waitingRecovery.beforeNativeStart({ ...config, skillsServicePort: undefined }),
            /valid service ports/);
        const recovering = waitingRecovery.start({ ...config, skillsServicePort: 1, systemManagerPort: port });
        await new Promise(setImmediate);
        const url = 'file:///fixture/waiting/index.html';
        let shown = 0;
        const window = Object.assign(new EventEmitter(), {
            isVisible: () => shown > 0,
            show() { shown++; this.emit('show'); },
            webContents: Object.assign(new EventEmitter(), {
                getURL: () => url, isLoadingMainFrame: () => false, isCrashed: () => false,
            }),
        });
        waitingHook.registerWaitingWindow(() => window, url);
        waitingHook.showInitialWaitingWindow(window);
        assert.equal(shown, 0);
        const restored = await recovering;
        assert.equal(restored.state, 'baseline-restored');
        assert.equal(restored.rollbackEvidence.rendererExitVerified, false);
        assert.equal(restored.rollbackEvidence.previousBootEnded, true);
        assert.equal(shown, 1);
        assert.deepEqual(requests, ['GET /skill/list']);
        assert.throws(() => service.begin(packets[0], currentBoot), /Exit fenced maintenance/);
        assert.equal(service.inMaintenanceBoot(currentBoot), true);
        const nextBoot = '33333333-3333-4333-8333-333333333333';
        t.mock.method(stockProcess, 'currentBootId', () => nextBoot);
        assert.deepEqual(await waitingRecovery.beforeNativeStart(config), {
            maintenanceApplied: false, bootId: nextBoot,
        });
        assert.equal(service.inMaintenanceBoot(nextBoot), false);
        assert.throws(() => service.begin(packets[0], nextBoot), /already used/);
    });

    test('pre-start maintenance holds the OTA lock and never runs after same-boot admission', linux, async (t) => {
        const { root, service, packets } = state(t);
        const developerSkillRoot = scratch();
        t.after(() => rmSync(developerSkillRoot, { recursive: true, force: true }));
        const currentBoot = stockProcess.currentBootId();
        const laterBoot = '22222222-2222-4222-8222-222222222222';
        const launch = service.begin(packets[0], boot);
        service.pinRenderer(launch, renderer(launch));
        const alias = registration.location(developerSkillRoot);
        symlinkSync(launch.loadedDirectory, alias);
        service.selection();

        assert.equal((await service.beforeStartupAdmission(currentBoot, () => assert.fail())).maintenanceApplied, false);
        await service.armMaintenance(boot, launch.launchId);
        await assert.rejects(service.beforeStartupAdmission(currentBoot, () => assert.fail('admission was already released')),
            /new boot/);
        const admitted = join(root, 'ota-startup-admission.json');
        const before = readFileSync(admitted);
        await assert.rejects(service.beforeStartupAdmission(laterBoot, directory => {
            assert.equal(registration.retireBeforeAdmission(developerSkillRoot, directory), true);
            throw new Error('cleanup interrupted before admission was saved');
        }), /interrupted/);
        assert.throws(() => readFileSync(join(alias, 'package.json')), { code: 'ENOENT' });
        assert.deepEqual(readFileSync(admitted), before);

        let release;
        let entered;
        const locked = new Promise(resolve => { entered = resolve; });
        const operation = service.beforeStartupAdmission(laterBoot, directory => new Promise(resolve => {
            release = () => resolve(registration.retireBeforeAdmission(developerSkillRoot, directory));
            entered();
        }));
        try {
            await Promise.race([locked, operation.then(() => assert.fail('Maintenance unlocked early'))]);
            await assert.rejects(service.beforeStartupAdmission(laterBoot, () => assert.fail('a second cleanup ran')),
                /already active/);
            await assert.rejects(service.cancelMaintenance(launch.launchId), /already active/);
        } finally {
            if (release) release();
        }
        const receipt = await operation;
        assert.equal(receipt.maintenanceApplied, true);
        assert.equal(receipt.aliasRemoved, false);
        assert.equal(service.selection().state, 'rollback-pending');

        await service.armMaintenance(laterBoot, launch.launchId);
        const missingRegistration = await service.recover(laterBoot, (...args) => {
            const { exit, waiting } = rollback(...args);
            return { exit, waiting };
        }, 1000);
        assert.equal(missingRegistration.state, 'rollback-pending');
        assert.equal((await service.recover(laterBoot, rollback, 1000)).state, 'baseline-restored');
        assert.equal((await service.beforeStartupAdmission(laterBoot, () => assert.fail('stale cleanup ran'))).maintenanceApplied,
            false);
        assert.equal(JSON.parse(readFileSync(admitted)).request, null);
    });

    test('a newer pending launch supersedes an armed older maintenance request', linux, async (t) => {
        const { service, packets } = state(t);
        const nextBoot = stockProcess.currentBootId();
        const original = service.begin(packets[0], boot);
        service.pinRenderer(original, renderer(original));
        service.selection();
        await service.armMaintenance(boot, original.launchId);
        assert.equal((await service.recover(boot, rollback, 1000)).state, 'baseline-restored');
        const newer = service.begin(packets[1], boot);

        assert.deepEqual(await service.beforeStartupAdmission(nextBoot, () => assert.fail('retired a newer alias')), {
            maintenanceApplied: false, bootId: nextBoot,
        });
        assert.equal(service.selection().invalidatedLaunch.launchId, newer.launchId);
    });

    test('refuses tampering, wrong device, stale offer and replaced key without selecting a trial', linux, (t) => {
        const { service, options, packets } = state(t);
        const candidate = packets[0];
        assert.throws(() => service.begin({ ...candidate, signature: Buffer.alloc(256) }, boot), /signature/);
        const files = { ...candidate.files, 'startup.js': Buffer.from('other bytes') };
        assert.throws(() => service.begin({ ...candidate, files }, boot));
        assert.throws(() => robot.open({ ...options, device: 'f'.repeat(32) }).begin(candidate, boot));
        assert.throws(() => robot.open({ ...options, publicKeySha256: 'f'.repeat(64) }));
        assert.throws(() => robot.open({ ...options, now: () => now + 50001 }).begin(candidate, boot), /expired/);
        assert.equal(service.selection().state, 'baseline');
    });

    test('an approval that expires during startup cannot confirm and can still roll back', linux, async (t) => {
        let clock = now;
        const { service, options, packets } = state(t, { now: () => clock });
        const candidate = packets[0];
        const expiresAt = JSON.parse(candidate.metadata).expiresAtMs;
        let expiredLaunchRefused = false;
        const receipt = await service.runTrial(candidate, boot, {
            activate(launch, pin) {
                assert.equal(service.verifySkillLaunch(launch.loadedDirectory, boot), 'trial');
                pin(renderer(launch));
                const observed = display(launch);
                observed.waiting.isCurrent = () => {
                    clock = expiresAt;
                    assert.throws(() => service.verifySkillLaunch(launch.loadedDirectory, boot), /expired/);
                    expiredLaunchRefused = true;
                    return true;
                };
                return observed;
            },
            restore: rollback,
        }, 3000);
        assert.equal(clock, expiresAt);
        assert.equal(expiredLaunchRefused, true);
        assert.equal(receipt.state, 'baseline-restored');
        assert.equal(robot.open(options).selection().state, 'baseline');
        // Even a subsequent clock correction cannot make this sequence reusable.
        clock = now;
        assert.throws(() => service.begin(candidate, boot), /already used/);
    });

    test('timeout and late health restore the baseline and retire the sequence', linux, async (t) => {
        const { service, options, packets } = state(t);
        let late;
        let cancelled;
        const result = await service.runTrial(packets[0], boot, {
            activate(launch, pin, cancellation) {
                pin(renderer(launch));
                cancelled = cancellation;
                return new Promise((resolve) => { late = () => resolve(display(launch)); });
            },
            restore: rollback,
        }, 50);
        assert.equal(cancelled.cancelled, true);
        assert.equal(result.state, 'baseline-restored');
        late();
        assert.equal(robot.open(options).selection().state, 'baseline');
        assert.throws(() => service.begin(packets[0], boot), /already used/);
        assert.equal(service.begin(packets[1], boot).version, '0.3.1');
    });

    test('restart rolls back an interrupted boot and requires exact exit proof and fresh waiting display', linux, async (t) => {
        const { service, options, packets } = state(t);
        const launch = service.begin(packets[0], boot);
        service.pinRenderer(launch, renderer(launch));
        const reopened = robot.open(options);
        const pending = reopened.selection();
        const nextBoot = '22222222-2222-4222-8222-222222222222';
        assert.equal(pending.state, 'rollback-pending');
        assert.equal((await reopened.recover(nextBoot, (expected) => rollback(expected), 500)).state, 'rollback-pending');
        assert.equal((await reopened.recover(nextBoot, (...args) => {
            const reports = rollback(...args);
            return { ...reports, exit: { ...reports.exit, pid: 124 } };
        }, 500)).state, 'rollback-pending');
        assert.equal((await reopened.recover(nextBoot, (...args) => {
            const reports = rollback(...args);
            return { ...reports, waiting: { ...reports.waiting, isCurrent: () => false } };
        }, 500)).state, 'rollback-pending');
        let ranFinalCheck = false;
        assert.equal((await reopened.recover(nextBoot, (...args) => ({
            ...rollback(...args),
            verifyRegistration: () => () => {
                ranFinalCheck = true;
                Atomics.wait(new Int32Array(new SharedArrayBuffer(4)), 0, 0, 300);
            },
        }), 250)).state, 'rollback-pending');
        assert.equal(ranFinalCheck, true);
        assert.equal((await reopened.recover(nextBoot, rollback, 500)).state, 'baseline-restored');
        assert.throws(() => reopened.begin(packets[0], boot), /already used/);
    });

    test('an invalid observer result or missing renderer pin never confirms a launch', linux, async (t) => {
        const { service, packets, options } = state(t);
        const result = await service.runTrial(packets[0], boot, {
            activate(launch) { return display(launch); },
            restore: rollback,
        }, 500);
        assert.equal(result.state, 'rollback-pending');
        assert.throws(() => robot.open(options).begin(packets[1], boot), /Restore and verify/);
    });

    test('stock rollback verifies a real Linux child exit and a fresh SSM waiting observation', linux, async (t) => {
        const { service, options, packets } = state(t);
        const currentBoot = stockProcess.currentBootId();
        const child = spawn(process.execPath, ['-e',
            "process.title = 'Startup ) fixture'; process.stdin.resume(); process.stdout.write('ready');"],
        { stdio: ['pipe', 'pipe', 'inherit'] });
        const exited = once(child, 'exit');
        t.after(async () => {
            if (child.exitCode === null && child.signalCode === null) child.kill();
            await exited;
        });
        assert.equal(String((await once(child.stdout, 'data'))[0]), 'ready');
        const launch = service.begin(packets[0], currentBoot);
        const pin = stockProcess.pin(launch, child.pid);
        assert.throws(() => stockProcess.pin({ ...launch, bootId: '0'.repeat(36) }, child.pid), /this boot/);
        service.pinRenderer(launch, pin);
        const restartedSupervisor = robot.open(options);
        const pending = restartedSupervisor.selection();
        assert.equal(await stockProcess.observeExit(pending, { cancelled: false }, '0'.repeat(36)), null);
        const stillRunning = await restartedSupervisor.recover(currentBoot, async (pending, cancellation, systemBootId) => ({
            exit: await stockProcess.observeExit(pending, cancellation, systemBootId),
            waiting: rollback(pending).waiting,
        }), 75);
        assert.equal(stillRunning.state, 'rollback-pending');
        assert.equal(stillRunning.rollbackEvidence, undefined);

        const waitingDocumentUrl = 'file:///fixture/stock-waiting/index.html';
        const waiting = Object.assign(new EventEmitter(), {
            visible: false, isVisible() { return this.visible; },
            webContents: Object.assign(new EventEmitter(), {
                getURL: () => waitingDocumentUrl,
                isCrashed: () => false,
                isLoadingMainFrame: () => false,
            }),
        });
        const result = await restartedSupervisor.recover(currentBoot, async (pending, cancellation, systemBootId) => {
            const waitingReceipt = new Promise((resolve) => {
                t.after(observer.observeRestoredStartupWaiting({ expected: pin, waitingDocumentUrl,
                    getWaitingWindow: () => waiting, timeoutMs: 2000 }, resolve));
            });
            const exitReceipt = stockProcess.observeExit(pending, cancellation, systemBootId);
            child.stdin.end();
            assert.deepEqual(await exited, [0, null]);
            waiting.visible = true;
            waiting.emit('show');
            const observed = await waitingReceipt;
            return { exit: await exitReceipt, waiting: { ...observed, isCurrentNow: observed.isCurrent },
                verifyRegistration: () => () => {} };
        }, 2500);
        assert.equal(result.state, 'baseline-restored');
        assert.deepEqual(result.rollbackEvidence, {
            sequence: JSON.parse(packets[0].metadata).sequence,
            launchId: launch.launchId,
            launchBootId: currentBoot,
            recoveryBootId: currentBoot,
            rendererExitVerified: true,
            rendererExitVerifiedBeforeCleanupTerminate: false,
            waitingScreenRecheckedAfterExitProof: true,
        });
        assert.equal(robot.open(options).selection().state, 'baseline');
    });

    test('SSM supervisor joins independent owner channels for activation and rollback', linux, async (t) => {
        for (const scenario of [
            'both owners confirm', 'waiting alone times out and restores', 'late skill cannot navigate',
            'an already navigated skill cannot navigate again',
        ]) {
            await t.test(scenario, async (sub) => {
                const healthy = scenario === 'both owners confirm';
                const late = scenario === 'late skill cannot navigate';
                const changed = scenario === 'an already navigated skill cannot navigate again';
                const { options, packets } = state(sub);
                const child = spawn(process.execPath, ['-e', "process.stdin.resume(); process.stdout.write('ready');"],
                    { stdio: ['pipe', 'pipe', 'inherit'] });
                const exited = once(child, 'exit');
                sub.after(async () => {
                    if (child.exitCode === null && child.signalCode === null) child.kill();
                    await exited;
                });
                assert.equal(String((await once(child.stdout, 'data'))[0]), 'ready');

                function channel() {
                    const client = new EventEmitter();
                    const server = new EventEmitter();
                    const requests = [];
                    client.send = (message, done) => {
                        requests.push(message);
                        setImmediate(() => { server.emit('message', message); done(); });
                    };
                    server.send = (message, done) => setImmediate(() => { client.emit('message', message); done(); });
                    return { client, server, requests };
                }
                function window(url, visible) {
                    const webContents = Object.assign(new EventEmitter(), {
                        url, getURL() { return this.url; }, isCrashed: () => false, isLoadingMainFrame: () => false,
                    });
                    return Object.assign(new EventEmitter(), { visible, isVisible() { return this.visible; }, webContents });
                }
                const waitingDoc = 'file:///fixture/stock-waiting/index.html';
                const waiting = window(waitingDoc, true);
                const skill = window('about:blank', false);
                skill.webContents.send = (event, channelName, expectedUrl) => {
                    assert.equal(event, 'openjibo-startup-renderer-identity');
                    assert.equal(expectedUrl, skill.webContents.url);
                    setImmediate(() => ipcMain.emit(channelName, { sender: skill.webContents }, child.pid));
                };
                const ipcMain = new EventEmitter();
                const skillChannel = channel();
                const waitingChannel = channel();
                const restoreChannel = channel();
                let finishPreparation;
                let navigations = 0;
                const hooks = {
                    armLaunchWaiting(expected) {
                        sub.after(owner.bindStartupLaunchWaitingOwner(waitingChannel.server,
                            { expected, getWaitingWindow: () => waiting, timeoutMs: 3000 }));
                        return waitingChannel.client;
                    },
                    startSkillPaused(expected) {
                        assert.equal(waiting.listenerCount('hide'), 1);
                        assert.equal(ipcMain.listenerCount('init-done'), 0);
                        sub.after(owner.bindStartupSkillOwner(skillChannel.server, {
                            expected, ipcMain, getSkillWindow: () => skill, timeoutMs: 3000,
                            navigate() {
                                navigations++;
                                assert.equal(ipcMain.listenerCount('init-done'), 1);
                                const request = skillChannel.requests.find(({ phase }) => phase === 'observe');
                                skillChannel.server.emit('message', request);
                                skill.webContents.emit('did-start-loading');
                                skill.webContents.url = pathToFileURL(join(expected.loadedDirectory, 'index.html')).href;
                                skill.webContents.emit('did-navigate', {}, skill.webContents.url);
                                skill.webContents.emit('did-finish-load');
                                skill.visible = true;
                                if (healthy) ipcMain.emit('init-done', { sender: skill.webContents });
                            },
                        }));
                        skillChannel.server.emit('message', {
                            ...expected, launchId: '0'.repeat(32), phase: 'observe', direction: 'request',
                            protocol: 'openjibo-startup-skill-health.v1', observationId: '1'.repeat(32),
                            requestId: '2'.repeat(32),
                        });
                        assert.equal(navigations, 0);
                        if (changed) skill.webContents.url = 'file:///fixture/unexpected.html';
                        if (late) return new Promise((resolve) => {
                            finishPreparation = () => {
                                skillChannel.server.emit('disconnect');
                                resolve(skillChannel.client);
                            };
                        });
                        waiting.visible = false;
                        waiting.emit('hide');
                        return skillChannel.client;
                    },
                    armRestoreWaiting(expected) {
                        const binding = owner.bindStartupWaitingOwner(restoreChannel.server, {
                            expected, getWaitingWindow: () => waiting, waitingDocumentUrl: waitingDoc, timeoutMs: 3000,
                        });
                        sub.after(binding);
                        restoreChannel.client.checkWaitingNow = binding.isCurrent;
                        return restoreChannel.client;
                    },
                    async restore() {
                        assert.equal(restoreChannel.server.listenerCount('message'), 1);
                        assert.ok(waiting.listenerCount('show') >= 1);
                        child.stdin.end();
                        assert.deepEqual(await exited, [0, null]);
                        waiting.visible = true;
                        waiting.emit('show');
                        return () => () => {};
                    },
                };
                const controller = supervisor.open(options, hooks, healthy ? 2000 : 300);
                const result = controller.run(packets[0]);
                await assert.rejects(controller.recover(), /already active/);
                assert.equal((await result).state, late || changed ? 'rollback-pending' : healthy ? 'confirmed' : 'baseline-restored');
                if (late) finishPreparation();
                await new Promise((resolve) => setImmediate(resolve));
                assert.equal(navigations, late || changed ? 0 : 1);
                assert.equal(skillChannel.requests.filter(({ phase }) => phase === 'observe').length, late ? 0 : 1);
                assert.equal(ipcMain.listenerCount('init-done'), 0);
                assert.equal(waiting.listenerCount('hide'), 0);
                assert.equal(waiting.listenerCount('show'), 0);
            });
        }
    });
}
