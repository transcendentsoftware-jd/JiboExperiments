import assert from 'node:assert/strict';
import { execFile, spawn } from 'node:child_process';
import { EventEmitter, once } from 'node:events';
import { chmodSync, lstatSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { connect, createServer } from 'node:net';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { setTimeout as delay } from 'node:timers/promises';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import { runInNewContext } from 'node:vm';
import wifi from '../../robot/skills/openjibo-welcome/wifi-setup.js';
import study from '../../robot/skills/openjibo-welcome/wifi-study-client.js';

const { createSetup, readQr } = wifi;

function fixture(options = {}) {
    const saved = new Set(['Existing profile']);
    const temporary = new Set();
    const removed = [];
    const states = [];
    let time = 0;
    let next = 1;
    let calls = 0;
    let failedOnce = false;
    const adapter = {
        async recover() {
            for (const id of temporary) await this.remove(id);
        },
        async scan() { return options.networks ?? ['Study Test', 'Study Test']; },
        async begin({ ssid }) {
            if (saved.has(ssid)) throw Object.assign(new Error('collision'), { code: 'profile-exists' });
            const id = next++;
            temporary.add(id);
            return id;
        },
        async status(id, budget) {
            assert(temporary.has(id));
            assert(budget > 0);
            return options.status ? options.status(++calls) : {
                ssid: 'Study Test', associated: true, dhcp: true, ipv4: '192.0.2.42',
            };
        },
        async remove(id) {
            if (options.failRemoval && !failedOnce) {
                failedOnce = true;
                throw new Error('failed removal');
            }
            assert(temporary.delete(id), 'only a trial-created profile can be removed');
            removed.push(id);
        },
    };
    function setup(onRender) {
        return createSetup(adapter, (state) => { states.push(state); onRender?.(state); }, {
            clock: () => time, wait: async (delay) => { time += delay; }, deadlineMs: 3, intervalMs: 1,
        });
    }
    return { saved, temporary, removed, states, setup };
}

test('decoded Wi-Fi QR imports a visible WPA network and decodes escaped punctuation', () => {
    assert.deepEqual(readQr(String.raw`WIFI:T:WPA;S:Study\;Test;P:pass\:word\\42;H:false;;`), {
        ssid: 'Study;Test', passphrase: 'pass:word\\42',
    });
    for (const payload of [
        'WIFI:T:WPA;S:Study Test;P:test-pass;T:WPA;;',
        'WIFI:T:WPA;S:Study Test;P:test-pass;TOKEN:example;;',
        'WIFI:T:WPA;S:Study Test;P:test-pass;H:true;;',
        'WIFI:T:WPA2-EAP;S:Study Test;P:test-pass;;',
        'WIFI:T:WPA;S:Study Test;P:test-pass;',
        '1/2\nlegacy chunk',
        'WIFI:T:WPA;S:Study Test;P:test-pass\n;;',
        'WIFI:T:WPA;S:' + 'é'.repeat(17) + ';P:test-pass;;',
    ]) assert.throws(() => readQr(payload), /^(Error: )?(invalid-|unsupported-)/);
});

test('scan handles empty results and removes duplicate names', async () => {
    assert.deepEqual(await fixture().setup().scan(), { code: 'networks', networks: ['Study Test'] });
    assert.deepEqual(await fixture({ networks: [] }).setup().scan(), { code: 'no-networks', networks: [] });
});

test('association requires a lease for the selected network before showing success', async () => {
    const f = fixture({ status: (poll) => ({
        ssid: poll === 1 ? 'Other network' : 'Study Test',
        associated: true,
        dhcp: true,
        ipv4: poll === 2 ? '169.254.1.10' : '192.0.2.42',
    }) });
    const setup = f.setup();
    assert.equal((await setup.join('Study Test', 'sample-pass')).code, 'joined');
    assert.deepEqual(f.states.map(({ code }) => code), ['starting-join', 'connecting', 'obtaining-address', 'joined']);
    assert(!JSON.stringify(f.states).includes('sample-pass'));
    assert.equal((await setup.cancel()).code, 'cancelled');
    assert.deepEqual(f.removed, [1]);
    assert.deepEqual([...f.saved], ['Existing profile']);
});

test('wrong credentials and an unavailable network roll back before retry', async () => {
    const statuses = ['wrong-passphrase', 'network-unavailable'];
    const f = fixture({ status: () => ({ code: statuses.shift() }) });
    const setup = f.setup();
    for (const code of ['wrong-passphrase', 'network-unavailable']) {
        assert.equal((await setup.join('Study Test', 'sample-pass')).code, code);
        assert.equal(f.temporary.size, 0);
    }
    assert.deepEqual(f.removed, [1, 2]);
});

test('association and DHCP failures time out separately and remove only the trial profile', async () => {
    for (const associated of [true, false]) {
        const f = fixture({ status: () => ({ ssid: 'Study Test', associated, dhcp: false, ipv4: null }) });
        assert.equal((await f.setup().join('Study Test', 'sample-pass')).code, associated ? 'dhcp-timeout' : 'join-timeout');
        assert.deepEqual(f.removed, [1]);
    }
});

test('cancel during join and reboot recovery remove the trial profile without touching saved profiles', async () => {
    const f = fixture({ status: (poll) => ({
        ssid: 'Study Test', associated: true, dhcp: poll > 1, ipv4: '192.0.2.42',
    }) });
    const first = f.setup((state) => { if (state.code === 'obtaining-address') first.cancel(); });
    assert.equal((await first.join('Study Test', 'sample-pass')).code, 'cancelled');
    assert.equal((await f.setup().join('Study Test', 'sample-pass')).code, 'joined');
    assert.deepEqual([...f.temporary], [2]);
    await f.setup().scan();
    assert.deepEqual(f.removed, [1, 2]);
    assert.deepEqual([...f.saved], ['Existing profile']);
});

test('saved profile collision is refused and a failed rollback blocks another join until retried', async () => {
    const f = fixture({ failRemoval: true });
    const setup = f.setup();
    assert.equal((await setup.join('Existing profile', 'sample-pass')).code, 'profile-exists');
    assert.equal((await setup.join('Study Test', 'sample-pass')).code, 'joined');
    assert.equal((await setup.cancel()).code, 'rollback-failed');
    assert.equal(await setup.join('Study Test', 'sample-pass'), undefined);
    assert.equal((await setup.cancel()).code, 'cancelled');
    assert.deepEqual(f.removed, [1]);
});

test('preview QR entry supports the touch keyboard and clears its status after a network change', async () => {
    const folder = new URL('../../robot/skills/openjibo-welcome/', import.meta.url);
    const html = readFileSync(new URL('wifi-preview.html', folder), 'utf8');
    assert.match(html, /<input id="qr" type="password"/);
    assert.match(html, /<input type="password" id="passphrase"/);
    assert.match(html, /default-src 'none'/);
    const { document, nodes } = fixtureDocument(html);
    const joins = [];
    const window = { OpenJiboWifi: {
        readQr,
        createSetup: (_adapter, render) => ({
            scan() { render({ code: 'networks', networks: ['Lab Guest'] }); },
            join: (...args) => joins.push(args),
        }),
    } };
    runInNewContext(readFileSync(new URL('wifi-form.js', folder), 'utf8'), { window, document });
    runInNewContext(readFileSync(new URL('wifi-preview.js', folder), 'utf8'), { window, document });
    nodes.passphrase.listeners.click();
    nodes['open-qr'].listeners.click();
    assert.equal(nodes['qr-fields'].hidden, false);
    assert.equal(nodes.wifi.attributes['data-keyboard-open'], 'true');
    const [characters, controls] = nodes.keyboard.children;
    const letter = characters.children[0].children[0];
    const [shift, , , space, remove] = controls.children;
    nodes.qr.value = 'WIFI';
    nodes.qr.setSelectionRange(1, 3);
    shift.listeners.click();
    letter.listeners.click();
    assert.equal(nodes.qr.value, 'WQI');
    assert.equal(letter.textContent, 'q');
    letter.listeners.click();
    space.listeners.click();
    remove.listeners.click();
    assert.equal(nodes.qr.value, 'WQqI');
    assert.equal(nodes.passphrase.value, '');
    nodes.passphrase.value = 'typed-passphrase';
    nodes['show-password'].listeners.click();
    assert.equal(nodes.passphrase.type, 'text');
    nodes.qr.value = 'WIFI:T:WPA;S:Study Test;P:';
    nodes.import.listeners.click();
    assert.equal(nodes['network-value'].textContent, 'Lab Guest');
    assert.equal(nodes.passphrase.value, 'typed-passphrase');
    assert.equal(nodes.passphrase.type, 'password');
    assert.equal(nodes.qr.value, 'WIFI:T:WPA;S:Study Test;P:');
    assert.equal(nodes.qr.focused, true);
    assert.equal(nodes['qr-fields'].hidden, false);
    assert.match(nodes.status.textContent, /Check the Wi-Fi QR text/);
    assert.deepEqual(joins, []);
    nodes.qr.value = 'WIFI:T:WPA;S:Study Test;P:sample-pass;;';
    nodes.import.listeners.click();
    assert.equal(nodes.qr.value, '');
    assert.equal(nodes['network-value'].textContent, 'Study Test');
    assert.equal(nodes['qr-fields'].hidden, true);
    assert.deepEqual(joins, []);
    nodes.join.listeners.submit({ preventDefault() {} });
    assert.deepEqual(joins, []);
    nodes.connect.listeners.click();
    assert.deepEqual(joins, [['Study Test', 'sample-pass']]);
    assert.equal(nodes.passphrase.value, 'sample-pass');
    assert.equal(nodes.passphrase.type, 'password');
    assert(!nodes.status.textContent.includes('sample-pass'));
    nodes['network-options'].children[0].listeners.click();
    assert.equal(nodes.passphrase.value, '');
    assert.equal(nodes.status.textContent, 'Choose a network.');
    letter.listeners.click();
    assert.equal(nodes.passphrase.value, 'q');
    assert.equal(nodes.qr.value, '');
});

function fixtureDocument(html) {
    function element() {
        return {
            value: '',
            hidden: false,
            options: [],
            get children() { return this.options; },
            focus() { this.focused = true; if (this.listeners.focus) this.listeners.focus(); },
            contains() { return false; },
            attributes: {},
            listeners: {},
            addEventListener(name, callback) { this.listeners[name] = callback; },
            appendChild(child) { this.options.push(child); },
            setAttribute(name, value) { this.attributes[name] = value; },
            setSelectionRange(start, end) { this.selectionStart = start; this.selectionEnd = end; },
            set textContent(value) { this.text = value; if (!value) this.options.length = 0; },
            get textContent() { return this.text; },
        };
    }
    const nodes = Object.fromEntries([...html.matchAll(/<[^>]*\bid="([^"]+)"[^>]*>/g)].map(([tag, id]) => {
        const node = element();
        node.hidden = /\shidden(?:\s|>)/.test(tag);
        node.maxLength = Number(tag.match(/\bmaxlength="(\d+)"/)?.[1] ?? -1);
        return [id, node];
    }));
    return { nodes, document: {
        getElementById: (id) => nodes[id], createElement: element, addEventListener() {},
    } };
}

test('changing networks clears the previous passphrase and QR draft without joining', async () => {
    const folder = new URL('../../robot/skills/openjibo-welcome/', import.meta.url);
    const { document, nodes } = fixtureDocument(readFileSync(new URL('wifi-preview.html', folder), 'utf8'));
    const ssid = 'Kitchen Guest Network 1234567890';
    const joins = [];
    const window = { OpenJiboWifi: wifi };
    runInNewContext(readFileSync(new URL('wifi-form.js', folder), 'utf8'), { window, document });
    window.mountOpenJiboWifi({
        async recover() {},
        async scan() { return ['Study Test', ssid, ssid]; },
        async begin(input) { joins.push(input); throw new Error('simulated refusal'); },
    });
    await waitFor(() => nodes.status.textContent === 'Choose a network.');
    assert.deepEqual(nodes['network-options'].children.map(({ textContent }) => textContent), ['Study Test', ssid]);
    assert.equal(nodes['network-options'].hidden, true);
    nodes.network.listeners.click();
    assert.equal(nodes['network-options'].hidden, false);
    nodes.wifi.listeners.keydown({ key: 'Escape', preventDefault() {} });
    assert.equal(nodes['network-options'].hidden, true);
    nodes['open-qr'].listeners.click();
    nodes.qr.value = 'WIFI:T:WPA;S:Study';
    nodes.network.listeners.click();
    nodes['network-options'].children[0].listeners.click();
    assert.equal(nodes.qr.value, 'WIFI:T:WPA;S:Study');
    nodes.network.listeners.click();
    nodes.passphrase.value = 'previous-pass';
    nodes['show-password'].listeners.click();
    nodes['network-options'].children[1].listeners.click();
    assert.equal(nodes['network-value'].textContent, ssid);
    assert.equal(nodes['network-options'].hidden, true);
    assert.equal(nodes.network.focused, true);
    assert.equal(nodes.passphrase.value, '');
    assert.equal(nodes.passphrase.type, 'password');
    assert.equal(nodes.qr.value, '');
    assert.equal(nodes['qr-fields'].hidden, false);
    nodes.network.listeners.click();
    nodes['network-options'].children[0].listeners.click();
    assert.equal(nodes.qr.value, '');
    nodes.network.listeners.click();
    nodes['network-options'].children[1].listeners.click();
    nodes.join.listeners.submit({ preventDefault() {} });
    assert.deepEqual(joins, []);
    nodes.passphrase.value = 'fixture-pass';
    nodes.connect.listeners.click();
    await waitFor(() => nodes.status.textContent.startsWith('Could not join.'));
    assert.equal(joins.length, 1);
    assert.equal(joins[0].ssid, ssid);
    assert.equal(joins[0].passphrase, 'fixture-pass');
});

test('touch controls stay in place and a rejected password can be revealed, edited and retried', async () => {
    const folder = new URL('../../robot/skills/openjibo-welcome/', import.meta.url);
    const html = readFileSync(new URL('wifi-preview.html', folder), 'utf8');
    const { document, nodes } = fixtureDocument(html);
    const window = { OpenJiboWifi: wifi };
    const scope = { window, document };
    runInNewContext(readFileSync(new URL('wifi-form.js', folder), 'utf8'), scope);
    const mount = window.mountOpenJiboWifi;
    window.mountOpenJiboWifi = (adapter) => mount(adapter, {
        intervalMs: 1, wait: () => Promise.resolve(),
    });
    runInNewContext(readFileSync(new URL('wifi-preview.js', folder), 'utf8'), scope);
    await waitFor(() => nodes.status.textContent === 'Choose a network.');

    const [characters, controls] = nodes.keyboard.options;
    const [shift, symbols, more, , remove, done] = controls.options;
    const firstButton = characters.options[0].options[0];
    const firstKey = () => characters.options[0].options[0].textContent;
    assert.equal(firstKey(), 'q');
    shift.listeners.click();
    assert.equal(firstKey(), 'Q');
    shift.listeners.click();
    assert.equal(firstKey(), 'q');
    symbols.listeners.click();
    assert.equal(firstKey(), '1');
    more.listeners.click();
    assert.equal(more.attributes['aria-pressed'], 'true');
    symbols.listeners.click();
    assert.equal(firstKey(), 'q');
    assert.equal(characters.options[0].options[0], firstButton);
    assert.equal(nodes.keyboard.options[1], controls);
    assert.deepEqual(controls.options.map((key) => key.textContent), ['Shift', 'Symbols', 'More', 'Space', 'Delete', 'Done']);

    const point = { identifier: 1, clientX: 20, clientY: 20 };
    const touch = (end) => {
        firstButton.listeners.touchstart({ touches: [point] });
        firstButton.listeners.touchend({ changedTouches: [end], preventDefault() {} });
    };
    touch(point);
    firstButton.listeners.click({ detail: 1 });
    assert.equal(nodes.passphrase.value, 'q');
    touch({ ...point, clientX: 40 });
    assert.equal(nodes.passphrase.value, 'q');
    firstButton.listeners.touchstart({ touches: [point] });
    firstButton.listeners.touchmove({ touches: [{ ...point, clientX: 40 }] });
    firstButton.listeners.touchend({ changedTouches: [point], preventDefault() {} });
    assert.equal(nodes.passphrase.value, 'q');
    firstButton.listeners.click({ detail: 0 });
    assert.equal(nodes.passphrase.value, 'qq');

    nodes.passphrase.listeners.click();
    assert.equal(nodes.wifi.attributes['data-keyboard-open'], 'true');
    done.listeners.click();
    assert.equal(nodes.wifi.attributes['data-keyboard-open'], 'false');
    nodes.network.value = 'Open Jibo Test';
    nodes.passphrase.value = 'openjibo-dxmo';
    nodes['show-password'].listeners.click();
    assert.equal(nodes.passphrase.type, 'text');
    const submit = () => nodes.connect.listeners.click();
    submit();
    await waitFor(() => /rejected the passphrase/.test(nodes.status.textContent));
    assert.equal(nodes.passphrase.value, 'openjibo-dxmo');
    assert.equal(nodes.passphrase.type, 'password');
    assert.equal(nodes.passphrase.disabled, false);
    nodes['show-password'].listeners.click();
    assert.equal(nodes.passphrase.type, 'text');
    nodes.passphrase.setSelectionRange(11, 11);
    remove.listeners.click();
    assert.equal(nodes.passphrase.value, 'openjibo-dmo');
    characters.options[0].options.find((key) => key.textContent === 'e').listeners.click();
    assert.equal(nodes.passphrase.value, 'openjibo-demo');
    submit();
    await waitFor(() => /Connected to Open Jibo Test/.test(nodes.status.textContent));
    assert.equal(nodes.passphrase.value, '');
    assert.equal(nodes.passphrase.type, 'password');
});

function pythonFixture(t) {
    const program = `
import json
import sys
from test_study_wifi_adapter import Fixture
import study_wifi_adapter as wifi

fixture = Fixture()
for line in sys.stdin:
    request = json.loads(line)
    action = request["action"]
    payload = request.get("payload") or {}
    try:
        trial = fixture.trial
        if action == "begin":
            receipt = trial.begin(payload["ssid"], payload["passphrase"], payload["routerCursor"])
            fixture.current = receipt["profileId"]
            fixture.addresses = ["192.0.2.42/24"]
        elif action == "status":
            receipt = trial.status(payload["trial"], payload.get("lease"))
        elif action == "remove":
            receipt = trial.remove(payload["trial"])
        elif action == "inspect":
            receipt = {"removed": fixture.deleted_addresses, "profiles": list(fixture.profiles),
                       "addresses": fixture.addresses, "journalCleared": fixture.saved is None,
                       "rollbackProof": fixture.receipt}
        else:
            receipt = getattr(trial, action)()
    except wifi.TrialError as error:
        receipt = {"error": str(error)}
    print(json.dumps(receipt))
`;
    const child = spawn(process.platform === 'win32' ? 'python' : 'python3', ['-B', '-u', '-c', program], {
        cwd: fileURLToPath(new URL('.', import.meta.url)),
        stdio: ['pipe', 'pipe', 'inherit'],
    });
    const pending = [];
    const calls = [];
    const replies = createInterface({ input: child.stdout });
    replies.on('line', (text) => {
        const { resolve, reject } = pending.shift();
        const reply = JSON.parse(text);
        if (reply.error) reject(Object.assign(new Error(reply.error), { code: reply.error }));
        else resolve(reply);
    });
    function ended(error) {
        while (pending.length) pending.shift().reject(error);
    }
    child.on('error', ended);
    child.on('close', (code) => ended(new Error(`Offline adapter exited with ${code}`)));
    t.after(() => { child.stdin.end(); });
    return { calls, invoke: (action, payload) => new Promise((resolve, reject) => {
        calls.push(action);
        pending.push({ resolve, reject });
        child.stdin.write(JSON.stringify({ action, payload }) + '\n');
    }) };
}

async function waitFor(check) {
    for (let attempt = 0; attempt < 300; attempt++) {
        if (check()) return;
        await delay(10);
    }
    assert.fail('Timed out waiting for the welcome flow');
}

test('packaged welcome reviews the verified lease for enrollment and rolls back the exact address', async (t) => {
    const folder = new URL('../../robot/skills/openjibo-welcome/', import.meta.url);
    const html = readFileSync(new URL('index.html', folder), 'utf8');
    assert.match(html, /<section id="wifi" hidden>/);
    const { document, nodes } = fixtureDocument(html);
    const { invoke, calls } = pythonFixture(t);
    let lease;
    const adapter = study.createAdapter(invoke, {
        cursor: () => ({ epoch: 'fixture-router', sequence: 10 }),
        lease: () => lease,
    });
    const window = {};
    const scope = {
        window, document, module: { exports: {} }, setTimeout, clearTimeout,
        require(name) {
            if (name === 'fs') return { lstatSync() { throw Object.assign(new Error('missing'), { code: 'ENOENT' }); } };
            if (name === '/opt/jibo/Skills/openjibo-welcome/wifi-electron.js') {
                return { directory: '/run/openjibo-oobe' };
            }
            assert.equal(name, '/opt/jibo/Skills/openjibo-welcome/wifi-study-client.js');
            return { createLocalAdapter: () => adapter };
        },
    };
    for (const name of ['wifi-setup.js', 'wifi-form.js']) {
        assert(html.includes(`<script src="${name}">`));
        runInNewContext(readFileSync(new URL(name, folder), 'utf8'), scope);
    }
    const mount = window.mountOpenJiboWifi;
    window.mountOpenJiboWifi = (client) => mount(client, { intervalMs: 15 });
    runInNewContext(readFileSync(new URL('wifi-welcome.js', folder), 'utf8'), scope);
    assert.deepEqual(calls, []);
    nodes['open-wifi'].listeners.click();
    await waitFor(() => nodes.status.textContent === 'Choose a network.');
    assert.equal(nodes.welcome.hidden, true);
    assert.equal(nodes.wifi.hidden, false);
    assert.deepEqual(nodes['network-options'].children.map((entry) => entry.textContent), ['Study Test']);
    nodes.passphrase.listeners.click();
    nodes['open-qr'].listeners.click();
    assert.equal(nodes['qr-fields'].hidden, false);
    assert.equal(nodes.wifi.attributes['data-keyboard-open'], 'true');
    nodes.qr.value = 'WIFI:T:WPA;S:Study Test;P:sample-pass;;';
    nodes.import.listeners.click();
    assert.equal(nodes.qr.value, '');
    assert.equal(calls.includes('begin'), false);
    nodes.join.listeners.submit({ preventDefault() {} });
    assert.equal(calls.includes('begin'), false);
    nodes.connect.listeners.click();
    await waitFor(() => nodes.status.textContent === 'Waiting for a verified DHCP lease…');
    assert.equal(nodes.passphrase.type, 'password');
    assert.equal(nodes.scan.disabled, true);
    assert.equal(nodes['setup-next'].hidden, true);
    lease = { epoch: 'fixture-router', sequence: 11, event: 'ACK',
        station: '02:00:00:00:00:01', address: '192.0.2.42' };
    await waitFor(() => nodes.status.textContent === 'Connected to Study Test · 192.0.2.42');
    assert.equal(nodes.passphrase.value, '');
    assert.equal(nodes.join.hidden, true);
    assert.equal(nodes['setup-next'].hidden, false);
    nodes['check-handoff'].listeners.click();
    await waitFor(() => nodes.status.textContent === 'Wi-Fi is ready. Server enrollment is pending.');
    const previousLease = lease;
    lease = undefined;
    nodes['check-handoff'].listeners.click();
    await waitFor(() => nodes.status.textContent.startsWith('Wi-Fi could not be verified.'));
    lease = previousLease;
    nodes['check-handoff'].listeners.click();
    await waitFor(() => nodes.status.textContent === 'Wi-Fi is ready. Server enrollment is pending.');
    nodes['remove-connection'].listeners.click();
    await waitFor(() => nodes.status.textContent === 'Trial profile removed.');
    assert.equal(nodes['setup-next'].hidden, true);
    assert.equal(nodes.join.hidden, false);
    assert.deepEqual(await invoke('inspect'), {
        removed: ['192.0.2.42/24'], profiles: [], addresses: [], journalCleared: true,
        rollbackProof: { boot: 'first', epoch: 'fixture-router', addressObservedBeforeRemoval: true,
            verifiedLeaseRecorded: true, trialAddressRemoved: true },
    });
});

test('the handoff check requires a verified join and cancellation waits for the status request', async () => {
    const states = [];
    const calls = [];
    const connected = { ssid: 'Study Test', associated: true, dhcp: true, ipv4: '192.0.2.42' };
    let finishStatus;
    const setup = createSetup({
        async begin() { return 'trial'; },
        status(_id, budget) {
            calls.push('status');
            if (calls.length === 1) return Promise.resolve(connected);
            assert.equal(budget, 5000);
            return new Promise(resolve => { finishStatus = resolve; });
        },
        interrupt() { calls.push('interrupt'); },
        async remove() { calls.push('remove'); },
    }, state => states.push(state.code));
    await setup.checkForHandoff();
    assert.deepEqual(calls, []);
    assert.equal((await setup.join('Study Test', 'sample-pass')).code, 'joined');
    const checking = setup.checkForHandoff();
    await waitFor(() => finishStatus);
    await setup.checkForHandoff();
    assert.deepEqual(calls, ['status', 'status']);
    const rollback = setup.cancel();
    assert.deepEqual(calls, ['status', 'status', 'interrupt']);
    finishStatus(connected);
    assert.equal((await checking).code, 'cancelled');
    assert.equal((await rollback).code, 'cancelled');
    assert.deepEqual(calls, ['status', 'status', 'interrupt', 'remove']);
    assert(!states.includes('server-setup-pending'));
});

test('the Welcome host relays enrollment status and retains Wi-Fi until provisioning rollback is verified', async () => {
    const folder = new URL('../../robot/skills/openjibo-welcome/', import.meta.url);
    const { document, nodes } = fixtureDocument(readFileSync(new URL('wifi-preview.html', folder), 'utf8'));
    const window = { OpenJiboWifi: wifi };
    runInNewContext(readFileSync(new URL('wifi-form.js', folder), 'utf8'), { window, document });
    const calls = [];
    let notify;
    let rollbackVerified = false;
    let wifiRemovalAllowed = false;
    window.mountOpenJiboWifi({
        async recover() {},
        async scan() { return ['Study Test']; },
        async begin() { return 'fixture-trial'; },
        async status() { return { ssid: 'Study Test', associated: true, dhcp: true, ipv4: '192.0.2.42' }; },
        async remove() {
            calls.push('remove-wifi');
            if (!wifiRemovalAllowed) throw new Error('simulated Wi-Fi removal failure');
        },
    }, { enrollment: {
        async recover() { return { baselineRestored: true }; },
        start(checkpoint, report) {
            assert.equal(JSON.stringify(checkpoint), '{"welcomeCheckpoint":"wifi-verified"}');
            calls.push('start-enrollment');
            notify = report;
        },
        async rollback() {
            calls.push('rollback-enrollment');
            return { baselineRestored: rollbackVerified };
        },
    } });
    await waitFor(() => nodes.status.textContent === 'Choose a network.');
    nodes.passphrase.value = 'sample-pass';
    nodes.connect.listeners.click();
    await waitFor(() => !nodes['setup-next'].hidden);
    assert.deepEqual(calls, []);
    nodes['check-handoff'].listeners.click();
    await waitFor(() => notify);
    notify('ready');
    assert.equal(nodes.status.textContent, 'Connected to the setup server.');
    notify('reconnecting');
    assert.equal(nodes.status.textContent, 'Reconnecting to the setup server…');
    nodes['remove-connection'].listeners.click();
    await waitFor(() => nodes.status.textContent.startsWith('Server rollback is incomplete'));
    assert.deepEqual(calls, ['start-enrollment', 'rollback-enrollment']);
    assert.equal(nodes['remove-connection'].textContent, 'Retry rollback');
    rollbackVerified = true;
    nodes['remove-connection'].listeners.click();
    await waitFor(() => nodes.status.textContent === 'Server setup restored. Wi-Fi rollback is incomplete.');
    assert.deepEqual(calls, ['start-enrollment', 'rollback-enrollment', 'rollback-enrollment', 'remove-wifi']);
    wifiRemovalAllowed = true;
    nodes['remove-connection'].listeners.click();
    await waitFor(() => nodes.status.textContent === 'Server setup restored. Trial Wi-Fi profile removed.');
    assert.deepEqual(calls, ['start-enrollment', 'rollback-enrollment', 'rollback-enrollment', 'remove-wifi', 'remove-wifi']);
});

test('Welcome startup gates Wi-Fi recovery and joins on verified provisioning recovery', async () => {
    const folder = new URL('../../robot/skills/openjibo-welcome/', import.meta.url);
    const { document, nodes } = fixtureDocument(readFileSync(new URL('wifi-preview.html', folder), 'utf8'));
    const window = { OpenJiboWifi: wifi };
    const calls = [];
    let baselineRestored = false;
    runInNewContext(readFileSync(new URL('wifi-form.js', folder), 'utf8'), { window, document });
    window.mountOpenJiboWifi({
        async recover() { calls.push('recover-wifi'); },
        async scan() { calls.push('scan'); return ['Study Test']; },
        async begin() { assert.fail('Startup recovery must not join Wi-Fi'); },
    }, { enrollment: {
        async recover() {
            calls.push('recover-provisioning');
            return { baselineRestored };
        },
    } });
    await waitFor(() => nodes.status.textContent.startsWith('Setup recovery is incomplete'));
    assert.deepEqual(calls, ['recover-provisioning']);
    assert.equal(nodes.scan.textContent, 'Retry recovery');
    assert.equal(nodes.connect.disabled, true);
    nodes.passphrase.value = 'sample-pass';
    nodes.connect.listeners.click();
    assert.deepEqual(calls, ['recover-provisioning']);
    baselineRestored = true;
    nodes.scan.listeners.click();
    await waitFor(() => nodes.status.textContent === 'Choose a network.');
    assert.deepEqual(calls, ['recover-provisioning', 'recover-provisioning', 'recover-wifi', 'scan']);
});

test('the stock Welcome entry point blocks Wi-Fi until a missing Unix provisioning socket recovers', {
    skip: process.platform !== 'linux',
}, async t => {
    const folder = new URL('../../robot/skills/openjibo-welcome/', import.meta.url);
    const source = name => readFileSync(new URL(name, folder), 'utf8');
    const { document, nodes } = fixtureDocument(source('index.html'));
    const scratch = mkdtempSync(join(tmpdir(), 'oj-welcome-pending-'));
    const socketPath = join(scratch, 'provisioning.sock');
    const trialPath = '/run/openjibo-oobe';
    const calls = [];
    let baselineRestored = false;
    const server = createServer(socket => {
        let line = '';
        socket.on('data', chunk => {
            line += chunk;
            if (!line.includes('\n')) return;
            assert.equal(line, 'recover\n');
            calls.push('recover-provisioning');
            socket.end(JSON.stringify({ baselineRestored }) + '\n');
        });
    });
    t.after(async () => {
        if (server.listening) await new Promise(resolve => server.close(resolve));
        rmSync(scratch, { recursive: true, force: true });
    });

    const fs = { lstatSync(name) {
        if (name === trialPath) return lstatSync(scratch);
        assert.equal(name, trialPath + '/provisioning.sock');
        return lstatSync(socketPath);
    } };
    const module = { exports: {} };
    runInNewContext(source('wifi-electron.js'), { module, process, require(name) {
        if (name === 'fs') return fs;
        assert.equal(name, 'net');
        return { connect(name) {
            assert.equal(name, trialPath + '/provisioning.sock');
            return connect(socketPath);
        } };
    } });
    const window = { OpenJiboWifi: wifi };
    runInNewContext(source('wifi-form.js'), { window, document });
    runInNewContext(source('wifi-welcome.js'), { window, document, require(name) {
        if (name === 'fs') return fs;
        if (name.endsWith('/wifi-electron.js')) return module.exports;
        assert.match(name, /\/wifi-study-client\.js$/);
        return { createLocalAdapter: () => ({
            async recover() { calls.push('recover-wifi'); },
            async scan() { calls.push('scan'); return ['Study Test']; },
            async begin() { assert.fail('The fixture must never join Wi-Fi'); },
        }) };
    } });

    nodes['open-wifi'].listeners.click();
    await waitFor(() => nodes.scan.textContent === 'Retry recovery');
    assert.equal(nodes.connect.disabled, true);
    assert.deepEqual(calls, []);
    server.listen(socketPath);
    await once(server, 'listening');
    chmodSync(socketPath, 0o600);

    nodes.scan.listeners.click();
    await waitFor(() => nodes.scan.textContent === 'Retry recovery');
    assert.equal(nodes.connect.disabled, true);
    assert.deepEqual(calls, ['recover-provisioning']);

    baselineRestored = true;
    nodes.scan.listeners.click();
    await waitFor(() => nodes.status.textContent === 'Choose a network.');
    assert.equal(nodes.connect.disabled, false);
    assert.deepEqual(calls, ['recover-provisioning', 'recover-provisioning', 'recover-wifi', 'scan']);
});

test('Cancel clears the real adapter address while the welcome flow is still waiting for an ACK', async (t) => {
    const { invoke } = pythonFixture(t);
    const adapter = study.createAdapter(invoke, {
        cursor: () => ({ epoch: 'fixture-router', sequence: 10 }),
        lease: () => null,
    });
    const stages = [];
    const setup = createSetup(adapter, (state) => stages.push(state.code), { intervalMs: 15 });
    const join = setup.join('Study Test', 'sample-pass');
    await waitFor(() => stages.includes('obtaining-address'));
    assert.equal((await setup.cancel()).code, 'cancelled');
    assert.equal((await join).code, 'cancelled');
    assert(!stages.includes('joined'));
    assert.deepEqual(await invoke('inspect'), {
        removed: ['192.0.2.42/24'], profiles: [], addresses: [], journalCleared: true,
        rollbackProof: { boot: 'first', epoch: 'fixture-router', addressObservedBeforeRemoval: true,
            verifiedLeaseRecorded: false, trialAddressRemoved: true },
    });
});

test('study client refuses joins without evidence and rejects an incomplete rollback receipt', async () => {
    const calls = [];
    const adapter = study.createAdapter(async (action) => {
        calls.push(action);
        return { profileRemoved: true, baselineRestored: false };
    }, { cursor: () => null });
    await assert.rejects(adapter.begin({ ssid: 'Study Test', passphrase: 'sample-pass' }), /lease-observer-unavailable/);
    assert.deepEqual(calls, []);
    await assert.rejects(adapter.remove('fixture'), /rollback-failed/);
    assert.deepEqual(calls, ['remove']);
});

test('local bridge keeps credentials off argv and ignores an ACK for another trial', async () => {
    const source = readFileSync(new URL('../../robot/skills/openjibo-welcome/wifi-study-client.js', import.meta.url), 'utf8');
    const token = 'openjibo-trial-' + 'a'.repeat(32);
    const calls = [];
    const scope = { module: { exports: {} }, process: { getuid: () => 0 }, setTimeout, clearTimeout, require(name) {
        if (name === 'fs') return {
            existsSync: (path) => path === '/usr/bin/python2.7',
            lstatSync: (path) => ({
                uid: 0, mode: 0o600, size: 100, isDirectory: () => !path.endsWith('.json'),
                isFile: () => path.endsWith('.json'),
            }),
            readFileSync: (path) => JSON.stringify(path.endsWith('cursor.json') ?
                { epoch: 'fixture-router', sequence: 10 } :
                { trial: 'unrelated', lease: { event: 'ACK' } }),
        };
        assert.equal(name, 'child_process');
        return { execFile(program, args, options, callback) {
            assert.equal(program, '/usr/bin/python2.7');
            assert.deepEqual([...args.slice(0, 2)], [
                '-B', '/opt/jibo/Skills/openjibo-welcome/study_wifi_adapter.py',
            ]);
            assert.equal(options.maxBuffer, 16384);
            return { once() {}, stdin: { on() {}, end(text) {
                calls.push({ argv: [...args], input: JSON.parse(text) });
                callback(null, JSON.stringify(args[2] === 'begin' ? { trial: token } : { associated: true }));
            } } };
        } };
    } };
    runInNewContext(source, scope);
    const adapter = scope.module.exports.createLocalAdapter();
    assert.equal(await adapter.begin({ ssid: 'Study Test', passphrase: 'sample-pass' }), token);
    await adapter.status(token, 500);
    assert.equal(calls[0].input.passphrase, 'sample-pass');
    assert(!calls[0].argv.join(' ').includes('sample-pass'));
    assert.equal(calls[1].input.lease, null);
});

test('a local helper that never calls back times out without letting recovery overlap it', async () => {
    const children = [];
    function exec(_program, args, _options, callback) {
        const child = new EventEmitter();
        child.pid = 123;
        child.stdin = { on() {}, end() {} };
        child.kill = (signal) => { child.signal = signal; };
        if (args[2] === 'recover') queueMicrotask(() => callback(null, '{"pending":false}'));
        children.push(child);
        return child;
    }
    const worker = study.createInvoker(exec, 'fixture-python', 10);
    const adapter = study.createAdapter((action, input) => worker.invoke(action, input, 15), {
        cursor: () => ({ epoch: 'fixture', sequence: 0 }),
    }, worker.interrupt);
    const screen = [];
    const setup = createSetup(adapter, (state) => screen.push(state.code));
    assert.equal((await setup.join('Study Test', 'sample-pass')).code, 'rollback-failed');
    assert.equal(children.length, 1);
    assert.equal(children[0].signal, 'SIGKILL');
    assert.deepEqual(screen, ['starting-join', 'rolling-back', 'rollback-failed']);
    assert.equal(await setup.join('Study Test', 'sample-pass'), undefined);
    children[0].emit('exit');
    assert.equal((await setup.cancel()).code, 'cancelled');
    assert.equal(children.length, 2);
});

test('cancel interrupts a real stuck subprocess before the controller starts rollback', async () => {
    let started;
    const ready = new Promise((resolve) => { started = resolve; });
    const actions = [];
    let exited = false;
    function exec(_program, args, options, callback) {
        const action = args[2];
        actions.push(action);
        if (action === 'recover') assert.equal(exited, true);
        const source = action === 'begin' ? 'setInterval(() => {}, 1000)' : 'console.log(JSON.stringify({pending:false}))';
        const child = execFile(process.execPath, ['-e', source], options, callback);
        if (action === 'begin') {
            child.once('exit', () => { exited = true; });
            started();
        }
        return child;
    }
    const worker = study.createInvoker(exec, 'fixture-python', 1000);
    const adapter = study.createAdapter(worker.invoke, {
        cursor: () => ({ epoch: 'fixture', sequence: 0 }),
    }, worker.interrupt);
    const setup = createSetup(adapter, () => {});
    const result = setup.join('Study Test', 'sample-pass');
    await ready;
    assert.equal((await setup.cancel()).code, 'cancelled');
    assert.equal((await result).code, 'cancelled');
    assert.deepEqual(actions, ['begin', 'recover']);
});

test('supplicant search, authentication and DHCP produce separate progress states', async () => {
    const stages = ['SCANNING', '4WAY_HANDSHAKE', 'COMPLETED'];
    const f = fixture({ status: (number) => ({
        ssid: 'Study Test', wpaState: stages[number - 1], associated: number === 3,
    }) });
    assert.equal((await f.setup().join('Study Test', 'sample-pass')).code, 'dhcp-timeout');
    assert.deepEqual(f.states.map(({ code }) => code), [
        'starting-join', 'searching-network', 'checking-passphrase', 'obtaining-address', 'rolling-back', 'dhcp-timeout',
    ]);
});

test('automatic join rejection before starting the helper skips rollback', async () => {
    const calls = [], trace = [], screen = [];
    const adapter = study.createAdapter(async (action) => calls.push(action), { cursor: () => null },
        null, (event) => trace.push(event));
    const setup = createSetup(adapter, (state) => screen.push(state.code));
    assert.equal((await setup.join('Study Test', 'sample-pass')).code, 'lease-observer-unavailable');
    assert.deepEqual(calls, []);
    assert.deepEqual(screen, ['starting-join', 'lease-observer-unavailable']);
    assert.deepEqual(trace, ['connect-pressed', 'screen-starting-join',
        'join-error-lease-observer-unavailable', 'screen-lease-observer-unavailable']);
});

test('a rollback with no reply leaves the screen recoverable without sending a second removal', async () => {
    let complete;
    let removes = 0;
    const adapter = {
        begin: async () => 1,
        status: async () => ({ ssid: 'Study Test', associated: true, dhcp: true, ipv4: '192.0.2.42' }),
        remove() { removes++; return new Promise((resolve) => { complete = resolve; }); },
    };
    const setup = createSetup(adapter, () => {}, { rollbackTimeoutMs: 15 });
    assert.equal((await setup.join('Study Test', 'sample-pass')).code, 'joined');
    assert.equal((await setup.cancel()).code, 'rollback-failed');
    assert.equal(await setup.join('Study Test', 'sample-pass'), undefined);
    const retry = setup.cancel();
    complete();
    assert.equal((await retry).code, 'cancelled');
    assert.equal(removes, 1);
});
