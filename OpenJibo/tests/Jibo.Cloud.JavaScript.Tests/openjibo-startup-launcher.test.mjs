import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import { mkdtempSync, readFileSync, realpathSync, rmdirSync, unlinkSync, writeFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';
import { runInNewContext } from 'node:vm';
import test from 'node:test';
import launcher from '../../robot/startup-launcher/launcher.js';
import readiness from '../../robot/startup-launcher/ssm-readiness.js';
import rendererObserver from '../../robot/startup-launcher/ssm-renderer-observer.js';

const { launchWhenReady, verifyPackage, skillPath } = launcher;
const staged = realpathSync(fileURLToPath(new URL('../../robot/skills/openjibo-startup', import.meta.url)));
const probe = { name: 'openjibo-startup', path: skillPath };
const { createSsmReadiness } = readiness;
const { createSsmRendererObserver } = rendererObserver;
const trialRoot = '/opt/jibo/openjibo-startup-observer-trial';
const trialSource = readFileSync(new URL('../../robot/startup-launcher/observer-trial.js', import.meta.url), 'utf8');

function trialEnvironment({ armed = true, valid = true, durable = true } = {}) {
    let claimed = false;
    const armText = 'openjibo-startup-observer-trial-v1\n';
    const modeHash = 'eba308fe847adc94ed0511354e5ae803a226384840313c2f7dc148aa3ef5e427';
    const configHash = 'fe99fe3327493ff0c6e2dac564f4d94d4c9a05544df1f6382b8e0da01c55118f';
    const absent = (code) => Object.assign(new Error(code), { code });
    const synchronized = [];
    const receipts = [];
    const fs = {
        realpathSync: (path) => path,
        lstatSync(path) {
            if (path === trialRoot + '/armed' && !armed) throw absent('ENOENT');
            return { uid: 0, mode: 0o700, size: path.endsWith('/armed') ? armText.length : 4,
                isDirectory: () => path === trialRoot, isFile: () => path !== trialRoot };
        },
        readFileSync(path) { return path.endsWith('/armed') ? armText : path; },
        openSync(path, mode, permissions) {
            if (path === trialRoot) { assert.equal(mode, 'r'); return 12; }
            assert.equal(path, trialRoot + '/attempted');
            assert.equal(mode, 'wx');
            assert.equal(permissions, 0o600);
            if (claimed) throw absent('EEXIST');
            claimed = true;
            return 11;
        },
        fsyncSync(fd) {
            if (!durable) throw new Error('storage error');
            synchronized.push(fd);
        },
        writeFileSync(path, text, options) {
            assert.equal(path, trialRoot + '/result.json');
            assert.equal(options.flag, 'wx');
            assert.equal(options.mode, 0o600);
            assert.equal(receipts.length, 0);
            receipts.push(JSON.parse(text));
        },
        closeSync() {},
    };
    const crypto = { createHash: () => ({ update: (value) => ({
        digest: () => valid ? (value.endsWith('/mode.json') ? modeHash : configHash) : 'unexpected',
    }) }) };
    return { synchronized, receipts, newProcess(onLaunch) {
        const module = { exports: {} };
        const logs = [];
        runInNewContext(trialSource, {
            __dirname: trialRoot, module, Buffer, setImmediate,
            console: { log: (line) => logs.push(line), error: (line) => logs.push(line) },
            require(name) {
                const modules = { fs, crypto, './ssm-renderer-observer': rendererObserver,
                    './launcher': { skillPath, verifyPackage: () => verifyPackage(staged), launchWhenReady: onLaunch } };
                assert.ok(modules[name]);
                return modules[name];
            },
        });
        return { start: module.exports.startTrial, logs };
    } };
}

function startupView() {
    const elements = {
        'view-screen': { className: 'center mode-empty' },
        'view-content': { className: 'center status-loading' },
        'view-message': { textContent: '' },
    };
    const document = {
        URL: 'file:///usr/local/bin/jibo-ssm/index.html',
        getElementById: (id) => elements[id] ?? null,
    };
    return { document, elements, ready() {
        elements['view-screen'].className = 'center mode-int-developer';
        elements['view-content'].className = 'center status-success';
        elements['view-message'].textContent = 'Waiting for skill to begin...';
    } };
}

function rendererWindow(view, { hold = false } = {}) {
    const pending = [];
    const contents = Object.assign(new EventEmitter(), {
        getURL: () => view.document.URL,
        isDestroyed: () => false,
        isCrashed: () => false,
        isLoadingMainFrame: () => false,
        executeJavaScript(source, userGesture, callback) {
            assert.equal(userGesture, false);
            const sample = runInNewContext(source, { document: view.document });
            assert.equal(typeof sample, 'boolean');
            if (hold) pending.push(() => callback(sample));
            else setImmediate(() => callback(sample));
        },
    });
    return { window: { webContents: contents }, contents, pending };
}

async function serve(t, handler) {
    const server = createServer(handler);
    await new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', resolve);
    });
    t.after(() => new Promise((resolve) => {
        server.close(resolve);
        server.closeAllConnections();
    }));
    return server.address().port;
}

function json(response, value) {
    response.writeHead(200, { 'Content-Type': 'application/json' });
    response.end(JSON.stringify(value));
}

async function fixture(t, options = {}) {
    const gets = { registry: 0, skills: 0 };
    const posts = [];
    const ssm = await serve(t, (request, response) => {
        if (request.method === 'GET' && request.url === '/skill/list') {
            gets.skills += 1;
            return json(response, { skills: options.records?.(gets.skills) ?? [probe] });
        }
        assert.equal(request.method, 'POST');
        assert.equal(request.url, '/launch-dev');
        let body = '';
        request.setEncoding('utf8');
        request.on('data', (chunk) => { body += chunk; });
        request.on('end', () => {
            posts.push({ contentType: request.headers['content-type'], body: JSON.parse(body) });
            if (!options.hang) json(response, { Status: options.status ?? 'OK' });
        });
    });
    const registry = await serve(t, (request, response) => {
        assert.equal(request.method, 'GET');
        assert.equal(request.url, '/registry');
        gets.registry += 1;
        if (options.hangRegistry) return;
        const records = options.registry?.(gets.registry, ssm) ?? [
            { name: 'skills-service', host: '127.0.0.1', port: ssm },
        ];
        json(response, { records });
    });
    return { gets, posts, run: (changes = {}) => new Promise((resolve) => launchWhenReady({
        registryPort: registry, isSsmReady: () => true, verifyPackage: () => verifyPackage(staged),
        timeoutMs: 800, requestTimeoutMs: 200, pollIntervalMs: 10, ...changes,
    }, resolve)) };
}

test('waits for SSM completion, registry and package registration, then launches once', async (t) => {
    const { gets, posts, run } = await fixture(t, {
        registry: (i, port) => i === 1 ? [] : [{ name: 'skills-service', host: '127.0.0.1', port }],
        records: (i) => i === 1 ? [] : [{ ...probe, path: skillPath + '/' }],
    });
    const view = startupView();
    const running = run({ isSsmReady: createSsmReadiness(() => view.document) });
    await delay(35);
    assert.deepEqual(gets, { registry: 0, skills: 0 });
    view.ready();
    assert.deepEqual(await running, { outcome: 'launch-acknowledged', launchDispatched: true });
    assert.equal(gets.skills, 2);
    assert.deepEqual(posts, [{ contentType: 'text/plain', body: { command: 'openjibo-startup' } }]);
});

test('the stock readiness signal rejects incomplete, failed, contradictory and foreign views', () => {
    const view = startupView();
    const isReady = createSsmReadiness(() => view.document);
    assert.equal(isReady(), false);
    view.ready();
    assert.equal(isReady(), true);
    view.elements['view-content'].className = 'center status-success status-error';
    assert.equal(isReady(), false);
    view.ready();
    view.elements['view-message'].textContent = 'Failed startup: test failure';
    assert.equal(isReady(), false);
    view.ready();
    view.elements['view-screen'].className = 'center mode-normal';
    assert.equal(isReady(), false);
    view.ready();
    view.document.URL = 'file:///opt/jibo/Skills/openjibo-startup/index.html';
    assert.equal(isReady(), false);
});

test('the launcher reads the live renderer through the legacy Electron callback', async (t) => {
    const view = startupView();
    const { window, contents } = rendererWindow(view);
    const { gets, posts, run } = await fixture(t);
    const running = run({ isSsmReady: undefined, observeSsmReady: createSsmRendererObserver(() => window) });
    await delay(35);
    assert.deepEqual(gets, { registry: 0, skills: 0 });
    view.ready();
    assert.deepEqual(await running, { outcome: 'launch-acknowledged', launchDispatched: true });
    assert.equal(posts.length, 1);
    assert.deepEqual(contents.eventNames(), []);
});

test('the armed main-process trial launches once even if SSM starts again', async (t) => {
    const view = startupView();
    const { window } = rendererWindow(view);
    const { posts, run } = await fixture(t);
    const environment = trialEnvironment();
    let launches = 0;
    let finish;
    const result = new Promise((resolve) => { finish = resolve; });
    function onLaunch(options, report) {
        launches += 1;
        assert.deepEqual(environment.synchronized, [11, 12]);
        assert.equal(options.timeoutMs, 180000);
        run({ ...options, isSsmReady: undefined, timeoutMs: 800 }).then((value) => {
            report(value);
            finish(value);
        });
    }
    const initial = environment.newProcess(onLaunch);
    initial.start(() => window);
    initial.start(() => window);
    environment.newProcess(onLaunch).start(() => window);
    await delay(30);
    assert.equal(launches, 1);
    assert.deepEqual(posts, []);
    view.ready();
    assert.deepEqual(await result, { outcome: 'launch-acknowledged', launchDispatched: true });
    assert.equal(posts.length, 1);
    assert.match(initial.logs[0], /launch-acknowledged/);
    assert.deepEqual(environment.receipts, [{ outcome: 'launch-acknowledged', launchDispatched: true }]);
});

test('unarmed, changed-baseline and unsynchronized trials leave normal startup alone', async () => {
    for (const settings of [{ armed: false }, { valid: false }, { durable: false }]) {
        const env = trialEnvironment(settings);
        const process = env.newProcess(() => assert.fail('trial must not launch'));
        process.start(() => assert.fail('trial must not observe the renderer'));
        await new Promise(setImmediate);
        assert.deepEqual(env.synchronized, []);
    }
});

test('pending OOBE waits for readiness and launches the pinned welcome once in each of two boots', async (t) => {
    const environment = await welcomeEnvironment(t);
    for (const suffix of ['1', '2']) {
        const view = startupView();
        const { window, contents } = rendererWindow(view);
        const begin = () => environment.start(suffix, () => window);
        const first = begin();
        const repeated = begin();
        await new Promise(setImmediate);
        assert.equal(environment.posts.length, Number(suffix) - 1);
        assert.equal(environment.synced.length, Number(suffix) * 2);
        view.ready();
        assert.match(await first, /launch-acknowledged/);
        assert.deepEqual(contents.eventNames(), []);
        assert.equal(environment.posts.length, Number(suffix));
        assert.equal(await repeated, undefined);
    }
    assert.deepEqual(environment.posts, Array.from({ length: 2 }, () => ({
        contentType: 'text/plain', body: { command: 'openjibo-welcome' },
    })));
});

test('OOBE timeout dispatches nothing, suppresses same-boot retries, and permits the next boot', async (t) => {
    const environment = await welcomeEnvironment(t);
    const stuck = rendererWindow(startupView(), { hold: true });
    assert.match(await environment.start('1', () => stuck.window, 70), /readiness-timeout/);
    assert.deepEqual(stuck.contents.eventNames(), []);
    const ready = startupView();
    ready.ready();
    const { window } = rendererWindow(ready);
    assert.equal(await environment.start('1', () => window), undefined);
    assert.deepEqual(environment.posts, []);
    assert.match(await environment.start('2', () => window), /launch-acknowledged/);
    environment.clearPending();
    assert.equal(await environment.start('3', () => window), undefined);
    assert.equal(environment.posts.length, 1);
});

async function welcomeEnvironment(t) {
    const source = readFileSync(new URL('../../robot/startup-launcher/oobe-boot.js', import.meta.url), 'utf8');
    const directory = '/opt/jibo/openjibo-oobe';
    const welcome = { name: 'openjibo-welcome', path: '/opt/jibo/Skills/openjibo-welcome' };
    const fixturePackage = realpathSync(mkdtempSync(join(tmpdir(), 'openjibo-welcome-')));
    const members = [
        ['openjibo-welcome', 'index.html'], ['openjibo-welcome', 'package.json'],
        ...['study_wifi_adapter.py', 'wifi-setup.js', 'wifi-form.js', 'wifi-study-client.js', 'wifi-welcome.js',
            'wifi-provisioning.js', 'wifi-electron.js', 'touch.css']
            .map((name) => ['openjibo-welcome', name]),
        ['openjibo-startup', 'startup.js'], ['openjibo-startup', 'openjibo-hero.png'],
    ];
    for (const [folder, name] of members) {
        const asset = new URL(`../../robot/skills/${folder}/${name}`, import.meta.url);
        const data = name.endsWith('.png') ? readFileSync(asset) : readFileSync(asset, 'utf8').replace(/\r\n/g, '\n');
        const destination = join(fixturePackage, name);
        writeFileSync(destination, data);
        t.after(() => unlinkSync(destination));
    }
    t.after(() => rmdirSync(fixturePackage));
    const { run, posts } = await fixture(t, { records: () => [probe, welcome] });
    const attempted = new Set();
    const synced = [];
    let pending = true;
    const flag = directory + '/pending';
    const pendingText = 'openjibo-oobe-pending-v1\n';
    const baseline = {
        '/var/jibo/mode.json': 'eba308fe847adc94ed0511354e5ae803a226384840313c2f7dc148aa3ef5e427',
        '/usr/local/etc/jibo-ssm/jibo-ssm-int-developer.json':
            'fe99fe3327493ff0c6e2dac564f4d94d4c9a05544df1f6382b8e0da01c55118f',
    };
    return { posts, synced, clearPending: () => { pending = false; }, start(boot, getWindow, timeoutMs = 800) {
        return new Promise((resolve, reject) => {
            const module = { exports: {} };
            let observing = false;
            const bootId = '924f691e-aeba-4622-887d-34243a00000' + boot;
            const fs = {
                realpathSync: (file) => file,
                lstatSync(file) {
                    if (file === flag && !pending) throw Object.assign(new Error(), { code: 'ENOENT' });
                    return { uid: 0, mode: file === directory ? 0o700 : 0o600, size: pendingText.length,
                        isDirectory: () => file === directory, isFile: () => file === flag || file in baseline };
                },
                readFileSync(file) {
                    if (file === flag) return pendingText;
                    return file === '/proc/sys/kernel/random/boot_id' ? bootId + '\n' : file;
                },
                openSync(file, mode, permissions) {
                    if (file === directory) return 2;
                    assert.equal(file, directory + '/attempted-' + bootId);
                    assert.equal(mode, 'wx');
                    assert.equal(permissions, 0o600);
                    if (attempted.has(file)) throw Object.assign(new Error(), { code: 'EEXIST' });
                    attempted.add(file);
                    return 1;
                },
                fsyncSync(fd) { synced.push(fd); },
                closeSync() {},
            };
            const modules = {
                fs, crypto: { createHash: () => ({ update: (file) => ({ digest: () => baseline[file] }) }) },
                './ssm-renderer-observer': rendererObserver,
                './launcher': {
                    verifyPackage(path, hashes) {
                        assert.equal(path, welcome.path);
                        verifyPackage(fixturePackage, hashes);
                    },
                    launchWhenReady(options, report) {
                        observing = true;
                        assert.equal(options.timeoutMs, 180000);
                        run({ ...options, isSsmReady: undefined, timeoutMs }).then(report, reject);
                    },
                },
            };
            runInNewContext(source, {
                __dirname: directory, module, Buffer, setImmediate,
                require: (name) => modules[name],
                console: { log: resolve, error: reject },
            });
            module.exports.startWelcome(getWindow);
            setImmediate(() => { if (!observing) resolve(); });
        });
    } };
}

test('a same-URL reload or a replaced BrowserWindow rejects a stale successful sample', async () => {
    for (const replaceWindow of [false, true]) {
        const view = startupView();
        view.ready();
        const previous = rendererWindow(view, { hold: true });
        let current = previous.window;
        const observe = createSsmRendererObserver(() => current);
        const results = [];
        observe((error, ready) => results.push([error, ready]));
        assert.equal(previous.pending.length, 1);
        if (replaceWindow) current = rendererWindow(startupView()).window;
        else previous.contents.emit('did-start-loading');
        previous.pending[0]();
        assert.deepEqual(results, [[null, false]]);
        assert.deepEqual(previous.contents.eventNames(), []);
    }
});

test('a foreign live window is never queried', () => {
    const view = startupView();
    view.ready();
    view.document.URL = 'file:///opt/jibo/Skills/openjibo-startup/index.html';
    const { window, pending } = rendererWindow(view, { hold: true });
    createSsmRendererObserver(() => window)((error, ready) => {
        assert.equal(error, null);
        assert.equal(ready, false);
    });
    assert.deepEqual(pending, []);
});

test('a hanging renderer read is cancelled at the launcher deadline', async (t) => {
    const view = startupView();
    view.ready();
    const { window, contents, pending } = rendererWindow(view, { hold: true });
    const { gets, posts, run } = await fixture(t);
    assert.deepEqual(await run({
        isSsmReady: undefined, observeSsmReady: createSsmRendererObserver(() => window), timeoutMs: 80,
    }), { outcome: 'readiness-timeout', launchDispatched: false });
    assert.deepEqual(contents.eventNames(), []);
    pending[0]();
    assert.deepEqual(gets, { registry: 0, skills: 0 });
    assert.deepEqual(posts, []);
});

test('an SSM renderer reload before dispatch invalidates the earlier readiness signal', async (t) => {
    const first = startupView();
    first.ready();
    let current = first;
    const { gets, posts, run } = await fixture(t, {
        records: () => {
            current = startupView();
            return [probe];
        },
    });
    assert.deepEqual(await run({ isSsmReady: createSsmReadiness(() => current.document), timeoutMs: 200 }), {
        outcome: 'readiness-timeout', launchDispatched: false,
    });
    assert.equal(gets.skills, 1);
    assert.deepEqual(posts, []);
});

test('available APIs are not sufficient without startup completion', async (t) => {
    const { gets, posts, run } = await fixture(t);
    assert.deepEqual(await run({ isSsmReady: () => false, timeoutMs: 45 }), {
        outcome: 'readiness-timeout', launchDispatched: false,
    });
    assert.deepEqual(gets, { registry: 0, skills: 0 });
    assert.deepEqual(posts, []);
});

test('an ambiguous skill list stays unready and times out without a launch', async (t) => {
    const { gets, posts, run } = await fixture(t, { records: () => [{ ...probe, path: '/somewhere-else' }, probe] });
    assert.deepEqual(await run({ timeoutMs: 150 }), { outcome: 'readiness-timeout', launchDispatched: false });
    assert.ok(gets.skills > 0);
    assert.deepEqual(posts, []);
});

test('the overall deadline cancels an in-flight readiness request', async (t) => {
    const { gets, posts, run } = await fixture(t, { hangRegistry: true });
    assert.deepEqual(await run({ timeoutMs: 100, requestTimeoutMs: 500 }), {
        outcome: 'readiness-timeout', launchDispatched: false,
    });
    assert.deepEqual(gets, { registry: 1, skills: 0 });
    assert.deepEqual(posts, []);
});

test('a failed package check prevents dispatch', async (t) => {
    const { posts, run } = await fixture(t);
    assert.deepEqual(await run({ verifyPackage: () => { throw new Error('changed bytes'); } }), {
        outcome: 'package-refused', launchDispatched: false,
    });
    assert.deepEqual(posts, []);
});

test('an unanswered dispatch is uncertain and is never retried', async (t) => {
    const { posts, run } = await fixture(t, { hang: true });
    assert.deepEqual(await run({ requestTimeoutMs: 150 }), { outcome: 'launch-uncertain', launchDispatched: true });
    assert.equal(posts.length, 1);
});

test('HTTP 200 with an SSM error is a rejected launch', async (t) => {
    const { posts, run } = await fixture(t, { status: 'ERROR' });
    assert.deepEqual(await run(), { outcome: 'launch-rejected', launchDispatched: true });
    assert.equal(posts.length, 1);
});
