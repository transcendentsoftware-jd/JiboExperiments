'use strict';

var crypto = require('crypto');
var fs = require('fs');
var path = require('path');

var identityPath = '/var/jibo/identity.json';
var stockBundle = '/opt/jibo/Jibo/Skills/@be/be/node_modules/@be/nimbus/index.js';
var stockHash = '59fcc567686966d6d99f724bd217dc1c1cebee33e03f58bd3db2ed6763ea0f93';
var anchor = '        data.mims = this.processSlimBehaviors(cloudBehaviors);';
var hook = '\n        try { require("./openjibo-serial-readout").apply(data); } catch (error) { /* Keep the stock prompt. */ }';
var hardwareQuestions = /^(?:what is|what's|tell me|say) your (?:hardware )?serial number$/;
var nameQuestions = /^(?:what is|what's|tell me|say) your serial name$/;

function apply(data, readIdentity) {
    var listen = data && data.listenResult;
    if (!listen || !listen.nlu || listen.nlu.intent !== 'robot_explains_serial_number' ||
            !listen.asr || typeof listen.asr.text !== 'string') return false;

    var question = listen.asr.text.trim().toLowerCase().replace(/\u2019/g, "'")
        .replace(/^[\s]*hey jibo[\s,]+/, '').replace(/[?.!]+$/, '').trim().replace(/\s+/g, ' ');
    var wantsName = nameQuestions.test(question);
    if (!wantsName && !hardwareQuestions.test(question)) return false;

    var responses = data.mims;
    if (!Array.isArray(responses) || responses.length !== 1 ||
            responses[0].mim_id !== 'SUP_GEN_ExplainSerialNumber') return false;

    var prompts = responses[0].prompts;
    if (!Array.isArray(prompts) || prompts.length !== 1 ||
            !prompts[0] || prompts[0].prompt_id !== 'SUP_GEN_ExplainSerialNumber_AN_01') return false;

    var identity;
    try {
        identity = (readIdentity || readLocalIdentity)();
    } catch (error) {
        return false;
    }
    if (!identity) return false;

    if (wantsName) {
        if (typeof identity.name !== 'string' || !/^[A-Za-z]{1,24}(?:-[A-Za-z]{1,24}){3}$/.test(identity.name))
            return false;
        prompts[0].prompt = 'My serial name is ' + identity.name.split('-').join(', ') + '.';
        return true;
    }

    if (typeof identity.serial_number !== 'string' || !/^BOJW-(?:[0-9]{4}-){3}[0-9]{4}$/.test(identity.serial_number))
        return false;
    var digitWords = ['zero', 'one', 'two', 'three', 'four', 'five', 'six', 'seven', 'eight', 'nine'];
    var groups = identity.serial_number.split('-').slice(1).map(function (group) {
        return group.split('').map(function (digit) { return digitWords[Number(digit)]; }).join(' ');
    });
    prompts[0].prompt = 'My hardware serial number is B O J W. ' + groups.join(', ') + '.';
    return true;
}

function readLocalIdentity() {
    if (fs.statSync(identityPath).size > 4096) return null;
    return JSON.parse(fs.readFileSync(identityPath, 'utf8'));
}

function patchBundle(source) {
    var offset = source.indexOf(anchor);
    if (offset === -1 || offset !== source.lastIndexOf(anchor) || source.indexOf(hook) !== -1)
        throw new Error('Nimbus bundle has an unsupported prompt-mapping hook');
    return source.replace(anchor, anchor + hook);
}

function fileHash(source) {
    return crypto.createHash('sha256').update(source).digest('hex');
}

function replaceFile(file, content, attributes) {
    var temporary = file + '.openjibo-new-' + process.pid;
    var fd = fs.openSync(temporary, 'wx', 0o600);
    try {
        try {
            fs.writeFileSync(fd, content);
            fs.fchownSync(fd, attributes.uid, attributes.gid);
            fs.fchmodSync(fd, attributes.mode & 0o777);
            fs.fsyncSync(fd);
        } finally {
            fs.closeSync(fd);
        }
        fs.renameSync(temporary, file);
    } catch (error) {
        fs.unlinkSync(temporary);
        throw error;
    }
}

function run(mode) {
    var attributes = fs.lstatSync(stockBundle);
    if (!attributes.isFile()) throw new Error('Expected a regular Nimbus bundle');
    var current = fs.readFileSync(stockBundle, 'utf8');
    var backup = stockBundle + '.openjibo-serial-original';
    var helper = path.join(path.dirname(stockBundle), 'openjibo-serial-readout.js');
    var original = fs.existsSync(backup) ? fs.readFileSync(backup, 'utf8') : current;
    if (fileHash(original) !== stockHash) throw new Error('Unrecognized stock Nimbus 1.9.2 bundle');
    var patched = patchBundle(original);
    if (current !== original && current !== patched) throw new Error('Nimbus changed since the stock bundle was recorded');

    if (mode === '--rollback') {
        if (current === patched) replaceFile(stockBundle, original, attributes);
        console.log('Stock Nimbus restored on disk');
        return;
    }
    if (mode !== '--install') throw new Error('Expected --install or --rollback');
    if (!fs.existsSync(backup)) fs.writeFileSync(backup, original, { flag: 'wx', mode: 0o600 });
    replaceFile(helper, fs.readFileSync(__filename), attributes);
    if (current === original) replaceFile(stockBundle, patched, attributes);
    console.log('Serial readout installed on disk. It loads with the next BE renderer start.');
}

module.exports = { apply: apply, patchBundle: patchBundle };
if (require.main === module) {
    try {
        run(process.argv[2]);
    } catch (error) {
        console.error(error.message);
        process.exitCode = 1;
    }
}
