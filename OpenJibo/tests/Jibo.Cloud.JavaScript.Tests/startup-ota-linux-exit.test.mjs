import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { EventEmitter, once } from 'node:events';
import fs from 'node:fs';
import fsPromises, { chmod, chown, mkdir, mkdtemp, readFile, realpath, rm, stat } from 'node:fs/promises';
import { syncBuiltinESMExports } from 'node:module';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import observer from '../../robot/startup-launcher/ssm-startup-health-observer.js';
import waitingIpc from '../../robot/startup-launcher/ssm-startup-waiting-rollback-ipc.js';
import ownerSocket from '../../robot/startup-launcher/ssm-startup-owner-socket.js';
import stockProcess from '../../robot/startup-launcher/stock-startup-process.js';
import waitingHook from '../../robot/startup-launcher/stock-startup-waiting-hook.js';
import skillLaunch from '../../robot/startup-launcher/stock-startup-skill-launch.js';

const { observeStartupWaitingOwner } = waitingIpc;
import { observeStartupRollback } from '../../scripts/bootstrap/startup-ota-lab-installer.mjs';
import { pinLinuxStartupProcess } from '../../scripts/bootstrap/startup-ota-lab-linux-exit.mjs';

test('Linux confirms process absence when a procfs stat read races with Startup exit',
    { skip: process.platform !== 'linux' }, async (t) => {
        const child = spawn(process.execPath, ['-e', "process.stdin.resume(); process.stdout.write('ready');"],
            { stdio: ['pipe', 'pipe', 'inherit'] });
        const exited = once(child, 'exit');
        t.after(async () => {
            if (child.exitCode === null && child.signalCode === null) child.kill();
            await exited;
        });
        await once(child.stdout, 'data');
        const { renderer, observeExit } = await pinLinuxStartupProcess({
            bootId: randomUUID(), launchId: randomUUID(), pid: child.pid
        });
        const originalReadFile = fsPromises.readFile;
        const readStat = t.mock.method(fsPromises, 'readFile', async (path, ...options) => {
            if (path === `/proc/${child.pid}/stat`) {
                throw Object.assign(new Error('Process exited during stat read'), { code: 'ESRCH' });
            }
            return originalReadFile(path, ...options);
        });
        syncBuiltinESMExports();
        try {
            assert.equal(await observeExit(renderer, AbortSignal.timeout(5000)), null);
            child.stdin.end();
            assert.deepEqual(await exited, [0, null]);
            assert.deepEqual(await observeExit(renderer, AbortSignal.timeout(5000)), {
                ...renderer, exitObserved: true
            });
        } finally {
            readStat.mock.restore();
            syncBuiltinESMExports();
        }
    });

test('a matching unreaped renderer is accepted as exited', { skip: process.platform !== 'linux' }, async (t) => {
    const boot = stockProcess.currentBootId();
    const launch = { bootId: boot, launchId: randomUUID() };
    const renderer = stockProcess.pin(launch, process.pid);
    const originalReadFile = fs.readFileSync;
    t.mock.method(fs, 'readFileSync', (path, ...options) => {
        const data = originalReadFile(path, ...options);
        if (path !== `/proc/${renderer.pid}/stat`) return data;
        const state = data.lastIndexOf(')') + 2;
        return data.slice(0, state) + 'Z' + data.slice(state + 1);
    });
    assert.equal(stockProcess.pinIfLive(launch, process.pid), null);
    const signal = AbortSignal.timeout(100);
    assert.deepEqual(await stockProcess.observeExit({ invalidatedLaunch: launch, renderer },
        { get cancelled() { return signal.aborted; } }, boot), { ...renderer, exitObserved: true });
});

test('owner preflight requires a private directory where the owner can bind a socket',
    { skip: process.platform !== 'linux' }, async (t) => {
        const root = await mkdtemp(join(await realpath(tmpdir()), 'openjibo-preflight-'));
        t.after(() => rm(root, { recursive: true, force: true }));
        const skill = spawn(process.execPath, ['-e', 'process.stdin.resume()'], { stdio: ['pipe', 'ignore', 'inherit'] });
        const exit = once(skill, 'exit');
        t.after(async () => {
            skill.stdin.end();
            await exit;
        });
        const helper = fileURLToPath(new URL('../../scripts/bootstrap/check-owner-channel-preflight.cjs', import.meta.url));
        for (const [mode, isPrivate, canBind, approved] of [
            [0o700, true, true, true],
            [0o500, true, false, false],
            [0o600, true, false, false],
            [0o755, false, true, false],
        ]) {
            await chmod(root, mode);
            const result = spawnSync(process.execPath, [helper, String(process.pid), String(skill.pid), root],
                { encoding: 'utf8', timeout: 5000 });
            assert.ifError(result.error);
            assert.equal(result.status, approved ? 0 : 2, result.stderr);
            const report = JSON.parse(result.stdout);
            assert.equal(report.directoryIsPrivate, isPrivate);
            assert.equal(report.directoryOwnerCanBind, canBind);
            assert.equal(report.ancestorSearchVerified, (mode & 0o100) !== 0 || process.getuid() === 0);
            assert.equal(report.directoryAndProcessOwnersCompatible, approved);
        }

        await chmod(root, 0o700);
        const intercept = String.raw`
            const fs = require('node:fs');
            const readlink = fs.readlinkSync;
            fs.readlinkSync = function (entry) {
                if (/^\/proc\/\d+\/ns\/user$/.test(entry)) {
                    throw Object.assign(new Error('fixture'), { code: process.env.TEST_USER_NS_ERROR });
                }
                return readlink.apply(this, arguments);
            };
            require(process.argv[1]);
        `;
        for (const [code, status] of [['ENOENT', 0], ['EACCES', 2]]) {
            const result = spawnSync(process.execPath, ['-e', intercept,
                helper, String(process.pid), String(skill.pid), root],
                { encoding: 'utf8', timeout: 5000, env: { ...process.env, TEST_USER_NS_ERROR: code } });
            assert.ifError(result.error);
            assert.equal(result.status, status, result.stderr);
            if (status === 0) assert.equal(JSON.parse(result.stdout).ancestorSearchVerified, true);
        }
    });

test('owner preflight refuses a private socket directory below an unsearchable parent',
    { skip: process.platform !== 'linux' }, async (t) => {
        const parent = await mkdtemp(join(await realpath(tmpdir()), 'openjibo-hidden-parent-'));
        t.after(async () => { await chmod(parent, 0o700); await rm(parent, { recursive: true, force: true }); });
        const directory = join(parent, 'socket');
        await mkdir(directory, { mode: 0o700 });
        const differentUser = process.getuid() === 0 ? { uid: 65534, gid: 65534 } : {};
        if (differentUser.uid) await chown(directory, differentUser.uid, differentUser.gid);
        else await chmod(parent, 0o600);
        const processes = [];
        t.after(async () => {
            for (const { child, exited } of processes) {
                child.stdin.end();
                await exited;
            }
        });
        for (let index = 0; index < 2; index++) {
            const child = spawn('/bin/cat', [],
                { stdio: ['pipe', 'ignore', 'inherit'], ...differentUser });
            processes.push({ child, exited: once(child, 'exit') });
            await once(child, 'spawn');
        }
        const helper = fileURLToPath(new URL('../../scripts/bootstrap/check-owner-channel-preflight.cjs', import.meta.url));
        const result = spawnSync(process.execPath, [helper, ...processes.map(({ child }) => String(child.pid)), directory],
            { encoding: 'utf8', timeout: 5000 });
        assert.ifError(result.error);
        assert.equal(result.status, 2, result.stderr);
        if (differentUser.uid) {
            const report = JSON.parse(result.stdout);
            assert.equal(report.ancestorSearchVerified, false);
            assert.equal(report.directoryAndProcessOwnersCompatible, false);
        } else {
            assert.equal(result.stdout, '');
        }
    });

test('private Unix socket carries stock waiting reports between separate processes',
    { skip: process.platform !== 'linux' }, async (t) => {
        const root = await mkdtemp(join(await realpath(tmpdir()), 'openjibo-owner-'));
        t.after(() => rm(root, { recursive: true, force: true }));
        await chmod(root, 0o755);
        assert.throws(() => ownerSocket.listen(root, 3000), /private Linux owner socket/);
        await chmod(root, 0o700);
        const listener = await ownerSocket.listen(root, 3000);
        t.after(listener.close);
        const modulePath = (name) => fileURLToPath(new URL('../../robot/startup-launcher/' + name, import.meta.url));
        const expected = { bootId: randomUUID(), launchId: randomUUID(), systemBootId: randomUUID() };
        const child = spawn(process.execPath, ['-e', `
            const { EventEmitter } = require('events');
            const { connect } = require(process.argv[1]);
            const { bindStartupWaitingOwner } = require(process.argv[2]);
            const expected = JSON.parse(process.argv[4]);
            connect(process.argv[3], 2000).then((channel) => {
                const url = 'file:///fixture/waiting.html';
                const waiting = Object.assign(new EventEmitter(), {
                    visible: false, isVisible() { return this.visible; },
                    webContents: Object.assign(new EventEmitter(), {
                        getURL: () => url, isCrashed: () => false, isLoadingMainFrame: () => false,
                    }),
                });
                bindStartupWaitingOwner(channel, { expected, getWaitingWindow: () => waiting,
                    waitingDocumentUrl: url, timeoutMs: 2000 });
                process.stdin.once('data', () => {
                    waiting.visible = true;
                    waiting.emit('show');
                    process.stdin.pause();
                });
                process.stdout.write('armed');
            }).catch((error) => { console.error(error); process.exitCode = 1; });
        `, modulePath('ssm-startup-owner-socket.js'), modulePath('ssm-startup-waiting-rollback-ipc.js'),
        listener.address, JSON.stringify(expected)], { stdio: ['pipe', 'pipe', 'inherit'] });
        const exited = once(child, 'exit');
        t.after(async () => {
            if (child.exitCode === null && child.signalCode === null) child.kill();
            await exited;
        });
        const armed = once(child.stdout, 'data');
        const channel = await listener.peer;
        assert.ok(channel);
        assert.equal(String((await armed)[0]), 'armed');
        assert.throws(() => ownerSocket.connect(listener.address, 2000), { code: 'ENOENT' });
        const abort = new AbortController();
        const receipt = observeStartupWaitingOwner(channel)(expected, abort.signal);
        child.stdin.end('show');
        const report = await receipt;
        assert.equal(report.waitingScreenVisible, true);
        assert.equal(await report.isCurrent(), true);
        abort.abort();
        listener.close();
        assert.deepEqual(await exited, [0, null]);
    });

test('paused skill hook navigates only on the private supervisor request',
    { skip: process.platform !== 'linux' }, async (t) => {
        const root = await mkdtemp(join(await realpath(tmpdir()), 'openjibo-skill-'));
        t.after(() => rm(root, { recursive: true, force: true }));
        const expected = { bootId: randomUUID(), launchId: randomUUID(), systemBootId: randomUUID(),
            loadedDirectory: '/fixture/openjibo-startup', skillName: 'openjibo-startup', version: '0.3.1' };
        const hook = fileURLToPath(new URL('../../robot/startup-launcher/stock-startup-skill-hook.js', import.meta.url));

        for (const authorize of [true, false]) {
            const listener = await ownerSocket.listen(root, 4000);
            const child = spawn(process.execPath, ['-e', `
                const { EventEmitter } = require('events');
                const { armPausedStartup } = require(process.argv[1]);
                const descriptor = JSON.parse(process.argv[2]);
                const ipcMain = new EventEmitter();
                let url = 'about:blank';
                let visible = false;
                const webContents = Object.assign(new EventEmitter(), {
                    getURL: () => url, isCrashed: () => false, isLoadingMainFrame: () => false,
                    send: (_, channel) => ipcMain.emit(channel,
                        { sender: webContents }, process.pid),
                });
                const skill = { webContents, isVisible: () => visible };
                armPausedStartup(descriptor, {
                    ipcMain, getSkillWindow: () => skill,
                    navigate() {
                        process.stdout.write('navigated');
                        webContents.emit('did-start-loading');
                        url = 'file://' + descriptor.expected.loadedDirectory + '/index.html';
                        webContents.emit('did-navigate', {}, url);
                        visible = true;
                        ipcMain.emit('init-done', { sender: webContents });
                    },
                    abandon() { process.stdout.write('abandoned'); },
                }).then(() => process.stdout.write('armed')).catch((error) => {
                    console.error(error);
                    process.exitCode = 1;
                });
            `, hook, JSON.stringify({ address: listener.address, expected, timeoutMs: 3000 })],
            { stdio: ['ignore', 'pipe', 'inherit'] });
            const closed = once(child, 'close');
            const armed = once(child.stdout, 'data');
            let output = '';
            child.stdout.on('data', (chunk) => { output += chunk; });
            try {
                const channel = await listener.peer;
                assert.ok(channel);
                assert.equal(String((await armed)[0]), 'armed');
                if (authorize) {
                    const abort = new AbortController();
                    let pid;
                    const report = await waitingIpc.observeStartupSkillOwner(channel)(expected, abort.signal,
                        (observedPid) => { pid = observedPid; });
                    assert.equal(report.rendererVisible, true);
                    assert.equal(pid, child.pid);
                    assert.equal(await report.isCurrent(), true);
                    abort.abort();
                } else {
                    listener.close();
                }
                assert.deepEqual(await closed, [0, null]);
                assert.equal(output, authorize ? 'armednavigated' : 'armedabandoned');
            } finally {
                listener.close();
                if (child.exitCode === null && child.signalCode === null) child.kill();
                await closed;
            }
        }
    });

test('skill launch derives a one-use socket from the approved path across processes',
    { skip: process.platform !== 'linux' }, async (t) => {
        const root = await mkdtemp(join(await realpath(tmpdir()), 'openjibo-launch-'));
        t.after(() => rm(root, { recursive: true, force: true }));
        const launchDirectory = join(root, randomUUID().replaceAll('-', ''));
        await mkdir(launchDirectory, { mode: 0o700 });
        const indexPath = join(launchDirectory, 'skill', 'index.html');
        const { address, expected } = skillLaunch.describe(root, indexPath, 3000);
        assert.equal(skillLaunch.describe(root, join(root, 'skill', 'index.html'), 3000), null);
        const abort = new AbortController();
        t.after(() => abort.abort());
        const cancel = { signal: abort.signal, get cancelled() { return abort.signal.aborted; } };
        const modulePath = (name) => fileURLToPath(new URL('../../robot/startup-launcher/' + name, import.meta.url));
        let child;
        let exited;
        const launch = skillLaunch.createLaunchAdapter(root, 3000, async (approved) => {
            assert.equal(approved, expected);
            assert.equal((await stat(address)).isSocket(), true);
            child = spawn(process.execPath, ['-e', `
                const { EventEmitter } = require('events');
                const descriptor = require(process.argv[1]).describe(process.argv[3], process.argv[4], 3000);
                const { armPausedStartup } = require(process.argv[2]);
                const ipcMain = new EventEmitter();
                let url = 'about:blank';
                const webContents = Object.assign(new EventEmitter(), {
                    getURL: () => url, isCrashed: () => false, isLoadingMainFrame: () => false,
                    send: (_, channel) => ipcMain.emit(channel,
                        { sender: webContents }, process.pid),
                });
                const skill = { webContents, isVisible: () => url !== 'about:blank' };
                armPausedStartup(descriptor, {
                    ipcMain, getSkillWindow: () => skill,
                    navigate() {
                        webContents.emit('did-start-loading');
                        url = 'file://' + process.argv[4];
                        webContents.emit('did-navigate', {}, url);
                        ipcMain.emit('init-done', { sender: webContents });
                        process.stdout.write('navigated');
                    },
                    abandon() { process.exitCode = 1; },
                }).catch(() => { process.exitCode = 1; });
            `, modulePath('stock-startup-skill-launch.js'), modulePath('stock-startup-skill-hook.js'), root, indexPath],
            { stdio: ['ignore', 'pipe', 'inherit'] });
            exited = once(child, 'close');
            t.after(async () => {
                if (child.exitCode === null && child.signalCode === null) child.kill();
                await exited;
            });
            assert.equal(String((await once(child.stdout, 'data'))[0]), 'navigated');
        });
        await assert.rejects(launch({ ...expected, launchId: 'f'.repeat(32) }, cancel), /approved candidate/);
        const peer = await launch(expected, cancel);
        await assert.rejects(stat(address), { code: 'ENOENT' });
        let pid;
        const report = await waitingIpc.observeStartupSkillOwner(peer)(expected, abort.signal, (childPid) => { pid = childPid; });
        assert.equal(report.rendererVisible, true);
        assert.equal(pid, child.pid);
        abort.abort();
        assert.deepEqual(await exited, [0, null]);
    });

test('registered stock waiting window proves hide and restore over its owner socket',
    { skip: process.platform !== 'linux' }, async (t) => {
        const root = await mkdtemp(join(await realpath(tmpdir()), 'openjibo-waiting-'));
        t.after(() => rm(root, { recursive: true, force: true }));
        const url = 'file:///fixture/stock-waiting/index.html';
        const bootId = randomUUID();
        const expected = { bootId, launchId: randomUUID(), systemBootId: bootId };
        const waiting = Object.assign(new EventEmitter(), {
            visible: true,
            isVisible() { return this.visible; },
            webContents: Object.assign(new EventEmitter(), {
                getURL: () => url, isCrashed: () => false, isLoadingMainFrame: () => false,
            }),
        });
        const adapter = waitingHook.createWaitingAdapter(root, 2000);
        waitingHook.registerWaitingWindow(() => waiting, url);

        const stillVisible = new AbortController();
        t.after(() => stillVisible.abort());
        const visiblePeer = await adapter.armRestoreWaiting(expected, stillVisible);
        const unchanged = await observeStartupWaitingOwner(visiblePeer)(expected, stillVisible.signal);
        assert.equal(await unchanged.isCurrent(), true);
        const visibleClosed = once(visiblePeer, 'disconnect');
        stillVisible.abort();
        await visibleClosed;

        const launch = new AbortController();
        t.after(() => launch.abort());
        const launchPeer = await adapter.armLaunchWaiting(expected, launch);
        const hidden = waitingIpc.observeStartupLaunchWaitingOwner(launchPeer)(expected, launch.signal);
        waiting.visible = false;
        waiting.emit('hide');
        const launched = await hidden;
        assert.equal(await launched.isCurrent(), true);
        waiting.webContents.emit('did-start-loading');
        assert.equal(await launched.isCurrent(), false);
        const launchClosed = once(launchPeer, 'disconnect');
        launch.abort();
        await launchClosed;

        const restore = new AbortController();
        t.after(() => restore.abort());
        const restorePeer = await adapter.armRestoreWaiting(expected, restore);
        const shown = observeStartupWaitingOwner(restorePeer)(expected, restore.signal);
        waiting.visible = true;
        waiting.emit('show');
        const restored = await shown;
        assert.equal(await restored.isCurrent(), true);
        waitingHook.registerWaitingWindow(() => waiting, url);
        assert.equal(await restored.isCurrent(), false);
        const restoreClosed = once(restorePeer, 'disconnect');
        restore.abort();
        await restoreClosed;
    });

test('reboot recovery observes the first stock show and releases it when arming fails',
    { skip: process.platform !== 'linux' }, async (t) => {
        const root = await mkdtemp(join(await realpath(tmpdir()), 'openjibo-reboot-'));
        t.after(() => rm(root, { recursive: true, force: true }));
        const url = 'file:///fixture/stock-waiting/index.html';
        const expected = { bootId: randomUUID(), launchId: randomUUID(), systemBootId: randomUUID() };
        function newWindow() {
            let shows = 0;
            const window = Object.assign(new EventEmitter(), {
                showCount: () => shows,
                isVisible: () => shows > 0,
                show() { shows++; this.emit('show'); },
                webContents: Object.assign(new EventEmitter(), {
                    getURL: () => url, isLoadingMainFrame: () => false, isCrashed: () => false,
                }),
            });
            waitingHook.registerWaitingWindow(() => window, url);
            return window;
        }
        const signal = new AbortController();
        t.after(() => signal.abort());
        const adapter = waitingHook.createWaitingAdapter(root, 1000);
        const window = newWindow();
        const armed = adapter.armRestoreWaiting(expected, signal);
        await Promise.resolve();
        waitingHook.showInitialWaitingWindow(window);
        assert.equal(window.isVisible(), false);
        const peer = await armed;
        const restored = await observeStartupWaitingOwner(peer)(expected, signal.signal);
        assert.equal(restored.systemBootId, expected.systemBootId);
        assert.equal(restored.waitingScreenVisible, true);
        assert.equal(await restored.isCurrent(), true);
        waitingHook.showInitialWaitingWindow(window);
        assert.equal(window.showCount(), 1);
        signal.abort();
        const retrySignal = new AbortController();
        t.after(() => retrySignal.abort());
        const retryPeer = await adapter.armRestoreWaiting(expected, retrySignal);
        const retried = await observeStartupWaitingOwner(retryPeer)(expected, retrySignal.signal);
        assert.equal(await retried.isCurrent(), true);
        assert.equal(window.showCount(), 1);
        retrySignal.abort();

        const retry = newWindow();
        const unavailable = waitingHook.createWaitingAdapter(join(root, 'missing'), 1000);
        const armingFailure = unavailable.armRestoreWaiting(expected, new AbortController());
        await Promise.resolve();
        waitingHook.showInitialWaitingWindow(retry);
        await assert.rejects(armingFailure, { code: 'ENOENT' });
        assert.equal(retry.isVisible(), true);

        const delayed = newWindow();
        const abandoned = waitingHook.createWaitingAdapter(root, 20).armRestoreWaiting(expected, new AbortController());
        await assert.rejects(abandoned, /expired before the initial show/);
        waitingHook.showInitialWaitingWindow(delayed);
        assert.equal(delayed.isVisible(), true);

        const displaced = newWindow();
        const replacing = adapter.armRestoreWaiting(expected, new AbortController());
        await Promise.resolve();
        waitingHook.showInitialWaitingWindow(displaced);
        const replacement = newWindow();
        waitingHook.showInitialWaitingWindow(replacement);
        await assert.rejects(replacing, /unavailable/);
        assert.equal(displaced.isVisible(), false);
        assert.equal(replacement.isVisible(), true);
    });

test('an armed SSM owner releases the channel if the coordinator never connects', async (t) => {
    const channel = new EventEmitter();
    const waiting = Object.assign(new EventEmitter(), { isVisible: () => true });
    const observed = new Promise((resolve) => {
        channel.on('removeListener', (event) => {
            if (event === 'disconnect') resolve();
        });
    });
    const stop = waitingIpc.bindStartupLaunchWaitingOwner(channel, {
        expected: { bootId: randomUUID(), launchId: randomUUID(), systemBootId: randomUUID() },
        timeoutMs: 30,
        getWaitingWindow: () => waiting,
    });
    t.after(stop);
    assert.equal(channel.listenerCount('message'), 1);
    assert.equal(waiting.listenerCount('hide'), 1);
    await observed;
    assert.equal(channel.listenerCount('message'), 0);
    assert.equal(waiting.listenerCount('hide'), 0);
});

test('Linux pins the original Startup process and proves its exit before rollback acceptance',
    { skip: process.platform !== 'linux' }, async (t) => {
        const child = spawn(process.execPath, ['-e', "process.title = 'Startup ) lab'; process.stdin.resume(); process.stdout.write('ready');"],
            { stdio: ['pipe', 'pipe', 'inherit'] });
        const exited = once(child, 'exit');
        t.after(async () => {
            if (child.exitCode === null && child.signalCode === null) child.kill();
            await exited;
        });
        const [ready] = await once(child.stdout, 'data');
        assert.equal(String(ready), 'ready');
        assert.match(await readFile('/proc/' + child.pid + '/comm', 'utf8'), /Startup \) lab/u);
        const invalidatedLaunch = { bootId: randomUUID(), launchId: randomUUID() };
        const { renderer, observeExit } = await pinLinuxStartupProcess({ ...invalidatedLaunch, pid: child.pid });
        assert.match(renderer.startTicks, /^[0-9]{1,20}$/u);
        assert.equal(renderer.pid, child.pid);
        const baselineSha256 = '1'.repeat(64);
        const observations = {
            invalidatedLaunch, renderer, baselineSha256, observeExit,
            observeWaiting: () => ({ ...renderer, waitingScreenVisible: true, isCurrent: () => true }),
            verifySelection: () => ({ packageSha256: baselineSha256 })
        };
        assert.deepEqual(await observeStartupRollback({ ...observations, timeoutMs: 65 }), { rollbackVerified: false });

        const waitingDocumentUrl = 'file:///fixture/stock-waiting/index.html';
        const waiting = Object.assign(new EventEmitter(), {
            visible: false,
            isVisible() { return this.visible; },
            webContents: Object.assign(new EventEmitter(), {
                getURL: () => waitingDocumentUrl,
                isCrashed: () => false,
                isLoadingMainFrame: () => false
            })
        });
        let stopWaiting;
        const waitingReceipt = new Promise((resolve) => {
            stopWaiting = observer.observeRestoredStartupWaiting({
                expected: renderer, waitingDocumentUrl, getWaitingWindow: () => waiting, timeoutMs: 5000
            }, resolve);
        });
        t.after(stopWaiting);
        const check = observeStartupRollback({
            ...observations,
            observeWaiting: (_, signal) => {
                signal.addEventListener('abort', stopWaiting, { once: true });
                return waitingReceipt;
            }
        });
        waiting.visible = true;
        waiting.emit('show');
        child.stdin.end();
        assert.deepEqual(await exited, [0, null]);
        assert.deepEqual(await check, { rollbackVerified: true });
        assert.deepEqual(waiting.eventNames(), []);
        await assert.rejects(pinLinuxStartupProcess({ ...invalidatedLaunch, pid: child.pid }), /could not pin/i);
        for (const stale of [
            { launchId: randomUUID() },
            { bootId: randomUUID() },
            { systemBootId: randomUUID() },
            { startTicks: renderer.startTicks + '0' }
        ]) {
            assert.equal(await observeExit({ ...renderer, ...stale }, new AbortController().signal), null);
        }
        assert.equal(await observeExit(renderer, AbortSignal.abort()), null);
        assert.deepEqual(await observeStartupRollback({ ...observations,
            observeWaiting: () => ({ ...renderer, waitingScreenVisible: true, isCurrent: () => false })
        }), { rollbackVerified: false });
    });

test('dedicated waiting-owner IPC rechecks after baseline verification and ignores stale replies', async (t) => {
    const ownerModule = fileURLToPath(new URL('../../robot/startup-launcher/ssm-startup-waiting-rollback-ipc.js', import.meta.url));
    for (const scenario of ['restored', 'hidden-before-recheck', 'missing-show']) {
        await t.test(scenario, async (caseTest) => {
            const invalidatedLaunch = { bootId: randomUUID(), launchId: randomUUID() };
            const renderer = { ...invalidatedLaunch, systemBootId: randomUUID(), pid: 1, startTicks: '1' };
            const worker = spawn(process.execPath, ['-e', `
                const { EventEmitter } = require('node:events');
                const { bindStartupWaitingOwner } = require(process.argv[1]);
                const expected = JSON.parse(process.argv[2]);
                const doc = 'file:///fixture/stock-waiting/index.html';
                const waiting = Object.assign(new EventEmitter(), {
                    visible: false, isVisible() { return this.visible; },
                    webContents: Object.assign(new EventEmitter(), {
                        getURL: () => doc, isCrashed: () => false, isLoadingMainFrame: () => false
                    })
                });
                const channel = new EventEmitter();
                channel.send = (message, callback) => {
                    if (message.phase === 'recheck') {
                        process.send({ ...message, requestId: '0'.repeat(32), current: true });
                    }
                    process.send(message, callback);
                };
                process.on('message', (message) => {
                    if (message.fixture === 'show') {
                        waiting.visible = true;
                        waiting.emit('show');
                    } else if (message.fixture === 'hide') {
                        waiting.visible = false;
                        waiting.emit('hide');
                        process.send({ fixture: 'hidden' });
                    } else if (message.fixture === 'listeners') {
                        process.send({ fixture: 'listeners', count: waiting.listenerCount('show') });
                    } else {
                        channel.emit('message', message);
                    }
                });
                process.on('disconnect', () => channel.emit('disconnect'));
                bindStartupWaitingOwner(channel, {
                    expected, waitingDocumentUrl: doc, timeoutMs: 5000, getWaitingWindow: () => waiting
                });
                process.send({ fixture: 'armed' });
            `, ownerModule, JSON.stringify(renderer)], { stdio: ['ignore', 'ignore', 'inherit', 'ipc'] });
            const exit = once(worker, 'exit');
            caseTest.after(async () => {
                if (worker.connected) worker.disconnect();
                await exit;
            });
            assert.deepEqual((await once(worker, 'message'))[0], { fixture: 'armed' });
            const baselineSha256 = '1'.repeat(64);
            const proof = observeStartupRollback({
                invalidatedLaunch, renderer, baselineSha256,
                timeoutMs: scenario === 'missing-show' ? 100 : 5000,
                observeExit: () => ({ ...renderer, exitObserved: true }),
                observeWaiting: observeStartupWaitingOwner(worker),
                verifySelection: async () => {
                    if (scenario === 'hidden-before-recheck') {
                        const hidden = once(worker, 'message');
                        worker.send({ fixture: 'hide' });
                        assert.deepEqual((await hidden)[0], { fixture: 'hidden' });
                    }
                    return { packageSha256: baselineSha256 };
                }
            });
            if (scenario !== 'missing-show') worker.send({ fixture: 'show' });
            assert.deepEqual(await proof, { rollbackVerified: scenario === 'restored' });
            const inspected = once(worker, 'message');
            worker.send({ fixture: 'listeners' });
            assert.deepEqual((await inspected)[0], { fixture: 'listeners', count: 0 });
            assert.equal(worker.listenerCount('message'), 0);
        });
    }
});
