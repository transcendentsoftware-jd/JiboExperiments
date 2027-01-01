import assert from 'node:assert/strict';
import test from 'node:test';
import readout from '../../scripts/bootstrap/openjibo-serial-readout.js';

const identity = { name: 'Amber-Cloud-Quiet-Birch', serial_number: 'BOJW-0001-2345-6789-0123' };

function turn(text) {
    return {
        listenResult: { nlu: { intent: 'robot_explains_serial_number' }, asr: { text } },
        mims: [{
            mim_id: 'SUP_GEN_ExplainSerialNumber',
            prompts: [{ prompt_id: 'SUP_GEN_ExplainSerialNumber_AN_01', prompt: 'The stock reply.' }],
        }],
    };
}

test('reads the hardware serial as letters and individual digits', () => {
    const data = turn('Hey Jibo, what’s your serial number? ');
    assert.equal(readout.apply(data, () => identity), true);
    assert.equal(data.mims[0].prompts[0].prompt,
        'My hardware serial number is B O J W. zero zero zero one, two three four five, six seven eight nine, zero one two three.');
});

test('reads the four-word serial name from the local identity', () => {
    const data = turn('Say your serial name');
    assert.equal(readout.apply(data, () => identity), true);
    assert.equal(data.mims[0].prompts[0].prompt, 'My serial name is Amber, Cloud, Quiet, Birch.');
});

test('keeps the stock reply for model questions, compounds, and unrelated replies', () => {
    const model = turn('Do you have a model number?');
    const compound = turn('What is your serial number and tell me a riddle?');
    const wrongIntent = turn('What is your serial number?');
    wrongIntent.listenResult.nlu.intent = 'knowledge_search';
    const wrongMim = turn('What is your serial number?');
    wrongMim.mims[0].mim_id = 'OTHER';
    for (const data of [model, compound, wrongIntent, wrongMim]) {
        assert.equal(readout.apply(data, () => assert.fail('should not read identity')), false);
        assert.equal(data.mims[0].prompts[0].prompt, 'The stock reply.');
    }
});

test('keeps the stock reply when the local identity is unavailable or invalid', () => {
    const data = turn('What is your hardware serial number?');
    assert.equal(readout.apply(data, () => { throw new Error('identity unavailable'); }), false);
    assert.equal(readout.apply(data, () => ({ serial_number: '<anim>fake</anim>' })), false);
    assert.equal(data.mims[0].prompts[0].prompt, 'The stock reply.');
});

test('patches only a single known prompt-mapping step', () => {
    const source = '        data.mims = this.processSlimBehaviors(cloudBehaviors);';
    const patched = readout.patchBundle(source);
    assert.ok(patched.startsWith(source + '\n'));
    assert.match(patched, /openjibo-serial-readout/);
    assert.throws(() => readout.patchBundle('irrelevant bundle'), /unsupported/);
    assert.throws(() => readout.patchBundle(source + source), /unsupported/);
    assert.throws(() => readout.patchBundle(patched), /unsupported/);
});
