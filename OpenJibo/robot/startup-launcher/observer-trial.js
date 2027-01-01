'use strict';

var crypto = require('crypto');
var fs = require('fs');
var launcher = require('./launcher');
var observer = require('./ssm-renderer-observer');

var trialDirectory = '/opt/jibo/openjibo-startup-observer-trial';
var armedText = 'openjibo-startup-observer-trial-v1\n';
var tag = '[openjibo-observer-trial] ';

function privateRootFile(stats) {
    return stats.uid === 0 && (stats.mode & 63) === 0;
}

function armed() {
    var flag = trialDirectory + '/armed';
    var stats;
    try { stats = fs.lstatSync(flag); }
    catch (error) { if (error.code === 'ENOENT') return false; throw error; }
    var directory = fs.lstatSync(trialDirectory);
    if (__dirname !== trialDirectory || fs.realpathSync(trialDirectory) !== trialDirectory ||
        !directory.isDirectory() || !privateRootFile(directory) || !stats.isFile() ||
        !privateRootFile(stats) || stats.size !== Buffer.byteLength(armedText) ||
        fs.readFileSync(flag, 'utf8') !== armedText) {
        throw new Error('Unexpected trial directory or arm file');
    }
    return true;
}

function checkHash(file, expected) {
    var stats = fs.lstatSync(file);
    if (!stats.isFile() || stats.size > 65536 ||
        crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex') !== expected) {
        throw new Error('Study baseline changed');
    }
}

function claim() {
    var fd;
    try { fd = fs.openSync(trialDirectory + '/attempted', 'wx', 384); }
    catch (error) { if (error.code === 'EEXIST') return false; throw error; }
    try { fs.fsyncSync(fd); }
    finally { fs.closeSync(fd); }
    fd = fs.openSync(trialDirectory, 'r');
    try { fs.fsyncSync(fd); }
    finally { fs.closeSync(fd); }
    return true;
}

function startTrial(getWindow) {
    setImmediate(function () {
        try {
            if (!armed()) return;
            checkHash('/var/jibo/mode.json', 'eba308fe847adc94ed0511354e5ae803a226384840313c2f7dc148aa3ef5e427');
            checkHash('/usr/local/etc/jibo-ssm/jibo-ssm-int-developer.json',
                'fe99fe3327493ff0c6e2dac564f4d94d4c9a05544df1f6382b8e0da01c55118f');
            if (!claim()) return;
            launcher.launchWhenReady({
                observeSsmReady: observer.createSsmRendererObserver(getWindow),
                verifyPackage: function () { launcher.verifyPackage(launcher.skillPath); },
                timeoutMs: 180000,
            }, function (result) {
                var receipt = JSON.stringify(result);
                try {
                    fs.writeFileSync(trialDirectory + '/result.json', receipt + '\n', { flag: 'wx', mode: 384 });
                } catch (_) { console.error(tag + 'result receipt unavailable'); }
                console.log(tag + receipt);
            });
        } catch (_) {
            console.error(tag + 'trial refused or unavailable');
        }
    });
}

module.exports = { startTrial: startTrial };
