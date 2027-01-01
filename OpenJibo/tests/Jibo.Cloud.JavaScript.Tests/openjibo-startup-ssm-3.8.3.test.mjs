import assert from 'node:assert/strict';
import {
    copyFileSync, mkdirSync, mkdtempSync, readFileSync, rmdirSync, unlinkSync,
    writeFileSync,
} from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import test from 'node:test';
import { selectStartup, systemManager } from './openjibo-ssm.fixture.mjs';

const startup = new URL('../../robot/skills/openjibo-startup/', import.meta.url);
const welcome = new URL('../../robot/skills/openjibo-welcome/', import.meta.url);
const skillName = 'openjibo-startup';

function stage(t, page = 'index.html', screen = startup) {
    const root = mkdtempSync(join(tmpdir(), 'openjibo-ssm-test-'));
    const builtIn = join(root, 'image-skills');
    const developer = join(root, 'developer-skills');
    const directory = join(developer, 'probe-directory');
    mkdirSync(builtIn);
    mkdirSync(developer);
    mkdirSync(directory);
    const files = [['package.json', 'package.json'], ['index.html', page], ['startup.js', 'startup.js'],
        ['openjibo-hero.png', 'openjibo-hero.png']];
    for (const [source, destination] of files) {
        const base = ['package.json', 'index.html'].includes(source) ? screen : startup;
        copyFileSync(new URL(source, base), join(directory, destination));
    }
    let staged = true;
    function removePackage() {
        if (!staged) return;
        for (const [, file] of files) unlinkSync(join(directory, file));
        rmdirSync(directory);
        staged = false;
    }
    t.after(() => {
        removePackage();
        for (const dir of [developer, builtIn, root]) rmdirSync(dir);
    });
    return { directory, removePackage, service: systemManager([builtIn, developer]) };
}

test('the local OOBE welcome replaces the waiting screen through the modeled handshake', (t) => {
    const { directory, service } = stage(t, 'index.html', welcome);
    const html = readFileSync(join(directory, 'index.html'), 'utf8');
    assert.match(html, /<h1>Welcome to Open Jibo<\/h1>/);
    assert.match(html, /<img src="openjibo-hero\.png"/);
    const png = readFileSync(join(directory, 'openjibo-hero.png'));
    assert.equal(png.readUInt32BE(16), 460);
    assert.equal(png.readUInt32BE(20), 460);
    service.request('POST', '/skill/refresh');
    service.request('POST', '/launch-dev', { command: 'openjibo-welcome' });
    service.acceptInitDone(service.openSkillSocket());
    assert.deepEqual(service.display.transitions, ['hide-waiting', 'show-skill']);
    assert.equal(service.windows[0].visible, true);
});

test('the real package dismisses the waiting screen through the modeled SSM handshake', (t) => {
    const { service } = stage(t);
    const config = { startSkill: skillName, singleSkill: true };
    assert.equal(selectStartup(service, config), false, 'files are not registered before refresh');
    service.calls.length = 0;
    service.request('POST', '/skill/refresh');
    assert.equal(selectStartup(service, config), true);
    assert.deepEqual(service.calls, [
        'POST /skill/refresh', 'GET /skill/list', 'GET /skill/list', 'POST /skill/launch',
    ]);
    assert.equal(service.display.waiting, true);
    assert.equal(service.windows[0].visible, false);
    const socket = service.openSkillSocket();
    assert.equal(service.display.waiting, true, 'the manager must process the WebSocket message');
    assert.equal(service.windows[0].visible, false, 'the renderer waits for show');
    service.acceptInitDone(socket);
    assert.equal(service.display.waiting, false);
    assert.deepEqual(service.display.transitions, ['hide-waiting', 'show-skill']);
    assert.deepEqual(service.windows, [{ entry: 'index.html', visible: true, signals: ['init-done'] }]);
});

test('a registered skill stays idle without a startup selection or with a wrong name', (t) => {
    const { service } = stage(t);
    service.request('POST', '/skill/refresh');
    assert.equal(selectStartup(service, { singleSkill: true }), false);
    assert.equal(selectStartup(service, { startSkill: 'probe-directory', singleSkill: true }), false);
    assert.deepEqual(service.calls, ['POST /skill/refresh', 'GET /skill/list']);
    assert.deepEqual(service.windows, []);
    assert.equal(service.display.waiting, true);
});

test('the renderer falls back to index.html when jibo.main is absent', (t) => {
    const { directory, service } = stage(t);
    const path = join(directory, 'package.json');
    const manifest = JSON.parse(readFileSync(path, 'utf8'));
    delete manifest.jibo;
    writeFileSync(path, JSON.stringify(manifest));
    service.request('POST', '/skill/refresh');
    assert.equal(selectStartup(service, { startSkill: skillName, singleSkill: true }), true);
    service.acceptInitDone(service.openSkillSocket());
    assert.deepEqual(service.windows, [{ entry: 'index.html', visible: true, signals: ['init-done'] }]);
});

test('jibo.main overrides the fallback as well as the Node entry point', (t) => {
    const { directory, service } = stage(t, 'probe.html');
    const path = join(directory, 'package.json');
    const manifest = JSON.parse(readFileSync(path, 'utf8'));
    manifest.jibo.main = 'probe.html';
    writeFileSync(path, JSON.stringify(manifest));
    service.request('POST', '/skill/refresh');
    assert.equal(selectStartup(service, { startSkill: skillName, singleSkill: true }), true);
    service.acceptInitDone(service.openSkillSocket());
    assert.deepEqual(service.windows, [{ entry: 'probe.html', visible: true, signals: ['init-done'] }]);
});

test('one developer launch returns to the idle screen and registry baseline after cleanup', (t) => {
    const { removePackage, service } = stage(t);
    const config = Object.freeze({ singleSkill: true });
    assert.equal(selectStartup(service, config), false);
    const baseline = service.request('GET', '/skill/list');
    service.request('POST', '/skill/refresh');
    service.request('POST', '/launch-dev', { command: skillName });
    service.acceptInitDone(service.openSkillSocket());
    assert.equal(service.display.waiting, false);
    assert.equal(service.windows[0].visible, true);

    service.request('POST', '/terminate', { command: skillName });
    removePackage();
    service.request('POST', '/skill/refresh');
    assert.equal(service.display.waiting, true);
    assert.equal(service.windows[0].visible, false);
    assert.deepEqual(service.display.transitions, ['hide-waiting', 'show-skill', 'restore-waiting']);
    assert.deepEqual(service.request('GET', '/skill/list'), baseline);
    assert.equal(selectStartup(service, config), false);
});
