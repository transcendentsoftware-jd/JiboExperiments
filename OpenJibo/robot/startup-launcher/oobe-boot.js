'use strict';

var fs = require('fs');
var crypto = require('crypto');
var launcher = require('./launcher');
var observer = require('./ssm-renderer-observer');

var directory = '/opt/jibo/openjibo-oobe';
var skillName = 'openjibo-welcome';
var skillPath = '/opt/jibo/Skills/' + skillName;
var pendingText = 'openjibo-oobe-pending-v1\n';
var hashes = {
    'index.html': '37368bff55b4b72a3be5ec8a2ef3a3f33ee062a3cdab0349ede1a497b1cf535a',
    'package.json': '774968541696635208d231c0f26c5b3c25a8ef727a030d7af16a8912a09a6a09',
    'study_wifi_adapter.py': 'fdabf1c903778c61a741c9b9ac50999d9f01239c2ef73285a0a0cd49023f2540',
    'wifi-setup.js': '0ad12ff4c456dfe38becc1f5fdad7a91335db934c5bf51fb67a9b9ef0fb6543b',
    'wifi-form.js': 'a117b9c9c14d1f48edeb4f2f65676e0a9ab146a9c9ef671b3af951adbd479480',
    'wifi-study-client.js': 'a195845ffcc00c4a121b6c6ded2a934b7da020b15cdf2e45c37ab30db2ad42d3',
    'wifi-welcome.js': 'e5173aea56c0d0bef935d7f3a67f651c12341939ece88a80307c96632e7b77b0',
    'wifi-electron.js': 'a051d8fa7fb2a11d64e38831a69099d52d6d957d99c76c2a18293ffc3e3b67d9',
    'wifi-provisioning.js': 'bd474ca6bdb29922913812b6b7ad242fa996049b8909f2525db65c512ec716d0',
    'touch.css': '717a805f360e354988243b2d0077cfea74200d7a2848c34c4941427691d9fc4c',
    'startup.js': '97bfe271d77c515ab2b03b34c8b807ea55f60eac3e6143227512d293318a4a3f',
    'openjibo-hero.png': '598127eb0e769e93c4f5754bbd9c614bf7ce04b023a9832262db162830fc973d',
};

function pending() {
    var flag = directory + '/pending';
    var stats;
    try { stats = fs.lstatSync(flag); }
    catch (error) { if (error.code === 'ENOENT') return false; throw error; }
    var parent = fs.lstatSync(directory);
    if (__dirname !== directory || fs.realpathSync(directory) !== directory ||
        !parent.isDirectory() || parent.uid !== 0 || (parent.mode & 63) !== 0 ||
        !stats.isFile() || stats.uid !== 0 || (stats.mode & 63) !== 0 ||
        stats.size !== Buffer.byteLength(pendingText) || fs.readFileSync(flag, 'utf8') !== pendingText) {
        throw new Error('Unexpected OOBE state');
    }
    return true;
}

function checkHash(file, expected) {
    var stats = fs.lstatSync(file);
    if (!stats.isFile() || stats.size > 65536 ||
        crypto.createHash('sha256').update(fs.readFileSync(file)).digest('hex') !== expected) {
        throw new Error('Unexpected SSM baseline');
    }
}

function claimBoot() {
    var bootId = fs.readFileSync('/proc/sys/kernel/random/boot_id', 'utf8').trim();
    if (!/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/.test(bootId)) {
        throw new Error('Invalid kernel boot ID');
    }
    var fd;
    try { fd = fs.openSync(directory + '/attempted-' + bootId, 'wx', 384); }
    catch (error) { if (error.code === 'EEXIST') return false; throw error; }
    try { fs.fsyncSync(fd); }
    finally { fs.closeSync(fd); }
    fd = fs.openSync(directory, 'r');
    try { fs.fsyncSync(fd); }
    finally { fs.closeSync(fd); }
    return true;
}

function startWelcome(getWindow) {
    setImmediate(function () {
        try {
            if (!pending()) return;
            checkHash('/var/jibo/mode.json', 'eba308fe847adc94ed0511354e5ae803a226384840313c2f7dc148aa3ef5e427');
            checkHash('/usr/local/etc/jibo-ssm/jibo-ssm-int-developer.json',
                'fe99fe3327493ff0c6e2dac564f4d94d4c9a05544df1f6382b8e0da01c55118f');
            if (!claimBoot()) return;
            launcher.launchWhenReady({
                skillName: skillName,
                observeSsmReady: observer.createSsmRendererObserver(getWindow),
                verifyPackage: function () {
                    if (!pending()) throw new Error('Setup is no longer pending');
                    launcher.verifyPackage(skillPath, hashes);
                },
                timeoutMs: 180000,
            }, function (result) {
                console.log('[openjibo-oobe] ' + JSON.stringify(result));
            });
        } catch (_) {
            console.error('[openjibo-oobe] welcome unavailable');
        }
    });
}

module.exports = { startWelcome: startWelcome };
