import assert from 'node:assert/strict';
import { execFileSync, spawn } from 'node:child_process';
import { createHash, generateKeyPairSync, sign } from 'node:crypto';
import { EventEmitter, once } from 'node:events';
import { createServer } from 'node:http';
import { mkdirSync, mkdtempSync, readFileSync, realpathSync, rmSync, symlinkSync, unlinkSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';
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
        waiting: { ...launch, systemBootId, waitingScreenVisible: true, isCurrent: () => Promise.resolve(true) },
    });
    const linux = { skip: process.platform !== 'linux' };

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

    test('waiting-process startup recovers a persisted interrupted trial across boots', linux, async (t) => {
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
        assert.equal((await recovering).state, 'baseline-restored');
        assert.equal(shown, 1);
        assert.equal(robot.open(options).selection().state, 'baseline');
        assert.throws(() => service.begin(packets[0], stockProcess.currentBootId()), /already used/);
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
        const cases = [
            { records: [{ ...stockRecord, path: stockRecord.path + '/' }], launch: true },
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
                    ota: options, skillsServicePort: server.address().port });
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

    async function exerciseStockRollback(t, { alreadyStopped = false, terminateStoppedStartup = false,
        showOnTerminate = true, registrationChanges = false, staleRunning = false, replacement = false, hideDuringCleanup } = {}) {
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
        let running = true;
        let staleAfterExit = false;
        let wrongPath = true;
        let listed = true;
        let visible = false;
        const url = 'file:///fixture/stock-waiting/index.html';
        const window = Object.assign(new EventEmitter(), {
            isVisible: () => visible,
            webContents: Object.assign(new EventEmitter(), {
                getURL: () => url, isLoadingMainFrame: () => false, isCrashed: () => false,
            }),
        });
        waitingHook.registerWaitingWindow(() => window, url);
        const calls = [];
        const server = createServer(async (request, response) => {
            calls.push(request.method + ' ' + request.url);
            if (request.url === '/skill/list') {
                const replaced = registrationChanges && !running && calls.length === 2;
                if (hideDuringCleanup === 'list' && calls.length === 6) {
                    visible = false;
                    window.emit('hide');
                }
                response.end(JSON.stringify({ skills: listed ? [
                    { name: 'openjibo-startup', path: wrongPath || replaced ? '/fixture/other' : alias + '/',
                        version: '0.3.1', running: running || staleAfterExit || replacement && calls.length === 3 },
                ] : [] }));
                if ((staleRunning || replacement) && !wrongPath && !running && !staleAfterExit && !visible) {
                    visible = true;
                    window.emit('show');
                }
                staleAfterExit = false;
            } else if (request.url === '/terminate') {
                const chunks = [];
                for await (const chunk of request) chunks.push(chunk);
                calls.push(Buffer.concat(chunks).toString());
                if (running) child.kill();
                await exited;
                running = false;
                staleAfterExit = true;
                if (showOnTerminate) {
                    visible = true;
                    window.emit('show');
                }
                response.destroy();
            } else if (request.url === '/skill/refresh') {
                assert.throws(() => readFileSync(join(alias, 'package.json')), { code: 'ENOENT' });
                listed = false;
                if (hideDuringCleanup === 'refresh') {
                    visible = false;
                    window.emit('hide');
                }
                response.writeHead(204).end();
            }
        });
        server.listen(0, '127.0.0.1');
        await once(server, 'listening');
        t.after(() => new Promise((resolve) => server.close(resolve)));
        const port = server.address().port;
        const controller = waitingRecovery.open({ ota: options, developerSkillRoot, socketDirectory: root,
            timeoutMs: 1500, skillsServicePort: port, systemManagerPort: port, terminateStoppedStartup });
        assert.equal((await controller.recover()).state, 'rollback-pending');
        assert.deepEqual(calls, ['GET /skill/list']);
        assert.equal(child.exitCode, null);
        assert.equal(JSON.parse(readFileSync(join(alias, 'package.json'))).name, 'openjibo-startup');
        wrongPath = false;
        calls.length = 0;
        if (alreadyStopped) {
            child.kill('SIGKILL');
            const [code, signal] = await exited;
            assert.equal(code, null);
            assert.equal(signal, 'SIGKILL');
            running = false;
            staleAfterExit = staleRunning;
            assert.equal(visible, false);
        }
        const outcome = await controller.recover();
        if (registrationChanges) {
            assert.equal(outcome.state, 'rollback-pending');
            assert.equal(outcome.rollbackEvidence, undefined);
            assert.deepEqual(calls, ['GET /skill/list', 'GET /skill/list']);
            assert.equal(JSON.parse(readFileSync(join(alias, 'package.json'))).name, 'openjibo-startup');
            return;
        }
        if (replacement) {
            assert.equal(outcome.state, 'rollback-pending');
            assert.equal(outcome.rollbackEvidence, undefined);
            assert.deepEqual(calls, ['GET /skill/list', 'GET /skill/list', 'GET /skill/list']);
            assert.equal(JSON.parse(readFileSync(join(alias, 'package.json'))).name, 'openjibo-startup');
            return;
        }
        if (hideDuringCleanup) {
            assert.equal(outcome.state, 'rollback-pending');
            assert.equal(outcome.rollbackEvidence, undefined);
            assert.equal(calls.includes('POST /skill/refresh'), hideDuringCleanup === 'refresh');
            if (hideDuringCleanup === 'list') {
                assert.equal(JSON.parse(readFileSync(join(alias, 'package.json'))).name, 'openjibo-startup');
            } else {
                assert.throws(() => readFileSync(join(alias, 'package.json')), { code: 'ENOENT' });
            }
            hideDuringCleanup = undefined;
            calls.length = 0;
            visible = true;
            assert.equal((await controller.recover()).state, 'baseline-restored');
            assert.deepEqual(calls, ['GET /skill/list', 'GET /skill/list', 'GET /skill/list', 'POST /skill/refresh', 'GET /skill/list']);
            return;
        }
        const expectedCalls = ['GET /skill/list'];
        if (!alreadyStopped) {
            expectedCalls.push('POST /terminate', '{"command":"openjibo-startup"}', 'GET /skill/list');
        }
        expectedCalls.push('GET /skill/list');
        if (!showOnTerminate || alreadyStopped && !staleRunning) {
            assert.equal(outcome.state, 'rollback-pending');
            assert.equal(outcome.rollbackEvidence, undefined);
            assert.equal(visible, false);
            assert.deepEqual(calls, expectedCalls);
            assert.equal(JSON.parse(readFileSync(join(alias, 'package.json'))).name, 'openjibo-startup');
            calls.length = 0;
            visible = true;
            assert.equal((await controller.recover()).state, 'baseline-restored');
            assert.deepEqual(calls, ['GET /skill/list', 'GET /skill/list', 'GET /skill/list', 'POST /skill/refresh', 'GET /skill/list']);
            return;
        }
        expectedCalls.push('GET /skill/list', 'POST /skill/refresh', 'GET /skill/list');
        assert.deepEqual(calls, expectedCalls);
        assert.equal(outcome.state, 'baseline-restored');
        assert.equal(outcome.rollbackEvidence.rendererExitVerified, true);
        assert.equal(outcome.rollbackEvidence.rendererExitVerifiedBeforeCleanupTerminate, false);
        assert.equal(outcome.rollbackEvidence.waitingScreenRecheckedAfterExitProof, true);
        assert.equal(visible, true);
        assert.equal(service.selection().state, 'baseline');
        assert.throws(() => service.begin(packets[0], stockProcess.currentBootId()), /already used/);
    }

    test('same-boot rollback stops only its pinned trial and verifies cleanup after a lost terminate reply',
        linux, t => exerciseStockRollback(t));

    test('an already-stopped renderer with a hidden waiting screen leaves rollback pending',
        linux, t => exerciseStockRollback(t, { alreadyStopped: true }));

    test('legacy opt-in cannot dispatch name-based termination for a stopped renderer',
        linux, t => exerciseStockRollback(t, { alreadyStopped: true, terminateStoppedStartup: true }));

    test('a live terminate without a waiting screen preserves registration for retry',
        linux, t => exerciseStockRollback(t, { showOnTerminate: false }));

    test('a dead renderer with a stale running record waits for SSM to stop without sending terminate',
        linux, t => exerciseStockRollback(t, { alreadyStopped: true, terminateStoppedStartup: true, staleRunning: true }));

    test('a waiting screen hidden during the final listing keeps the alias for a successful retry',
        linux, t => exerciseStockRollback(t, { hideDuringCleanup: 'list' }));

    test('a waiting screen hidden during refresh can retry without republishing the revoked alias',
        linux, t => exerciseStockRollback(t, { hideDuringCleanup: 'refresh' }));

    test('a running replacement discovered after waiting restoration blocks registration cleanup',
        linux, t => exerciseStockRollback(t, {
            alreadyStopped: true, terminateStoppedStartup: true, staleRunning: true, replacement: true
        }));

    test('a changed stopped registration is left alone after the exit proof',
        linux, t => exerciseStockRollback(t, {
            alreadyStopped: true, terminateStoppedStartup: true, registrationChanges: true
        }));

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
            return { exit: await exitReceipt, waiting: await waitingReceipt };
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
                        sub.after(owner.bindStartupWaitingOwner(restoreChannel.server, {
                            expected, getWaitingWindow: () => waiting, waitingDocumentUrl: waitingDoc, timeoutMs: 3000,
                        }));
                        return restoreChannel.client;
                    },
                    async restore() {
                        assert.equal(restoreChannel.server.listenerCount('message'), 1);
                        assert.ok(waiting.listenerCount('show') >= 1);
                        child.stdin.end();
                        assert.deepEqual(await exited, [0, null]);
                        waiting.visible = true;
                        waiting.emit('show');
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
