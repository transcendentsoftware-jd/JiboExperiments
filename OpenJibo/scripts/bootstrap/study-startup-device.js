'use strict';

// Explicit study shell commands. The operator endpoint runs separately in SSM.
var fs = require('fs');
var path = require('path');
var crypto = require('crypto');
var transaction = require('./study-startup-hook-transaction.js');
var root = '/var/jibo/oj-study';

function check(value, message) {
    if (!value) throw new Error(message);
}

function privateDir(dir, create) {
    if (create) {
        try { fs.mkdirSync(dir, 448); }
        catch (error) { if (error.code !== 'EEXIST') throw error; }
    }
    var info = fs.lstatSync(dir);
    check(info.isDirectory() && fs.realpathSync(dir) === dir &&
        info.uid === process.getuid() && !(info.mode & 63), 'Expected an owner-only study directory.');
    return dir;
}

try {
    var action = process.argv[2];
    var id = process.argv[3];
    var lib = fs.realpathSync('/usr/local/bin/jibo-ssm/lib');
    check(process.getuid() === 0 && /^[a-f0-9]{16}$/.test(id), 'Expected a root study shell and a pinned trial identifier.');
    privateDir(root, false);
    var stage = privateDir(path.join(root, id), false);
    var hookBundle = privateDir(path.join(stage, 'hook-bundle'), false);
    var mod = privateDir(path.join(hookBundle, 'hooks'), false);
    var config = require(path.join(mod, 'waiting-recovery-config.js'));
    var ota = require(path.join(mod, 'stock-startup-ota.js'));
    var boot = require(path.join(mod, 'stock-startup-process.js')).currentBootId;
    var journal = privateDir(path.join(stage, 'hook-journal'), action === 'install');
    var digest = process.argv[4];
    var stateFile = path.join(root, 'ota', 'ota-state.json');
    var enable = path.join(stage, 'control', 'enabled');
    var output;
    if (action === 'install') {
        check(typeof digest === 'string' && /^[a-f0-9]{64}$/.test(digest), 'Expected the prepared hook manifest pin.');
        check(crypto.createHash('sha256').update(fs.readFileSync(path.join(hookBundle, 'manifest.json'))).digest('hex') === digest,
            'Hook manifest changed in transit.');
        privateDir(path.join(stage, 'control'), true);
        privateDir(path.join(stage, 'socket'), true);
        var otaDir = path.join(root, 'ota');
        var fresh = false;
        try { fs.mkdirSync(otaDir, 448); fresh = true; }
        catch (error) { if (error.code !== 'EEXIST') throw error; }
        privateDir(otaDir, false);
        check(config.ota.root === otaDir, 'Unexpected persistent OTA journal path.');
        if (fresh) {
            check(config.attended.expectedFloor === 0, 'Cannot initialize a nonzero sequence floor.');
            var baseline = {};
            ota.fileNames.forEach(function (name) {
                baseline[name] = fs.readFileSync(path.join(stage, 'packet', 'baseline', name));
            });
            ota.initialize(config.ota, baseline);
        }
        var state = JSON.parse(fs.readFileSync(stateFile, 'utf8'));
        check(state.phase === 'baseline' && state.floor === config.attended.expectedFloor, 'Study journal is not at the approved baseline and floor.');
        ota.open(config.ota).verifySkillLaunch(path.join(otaDir, 'baseline'), boot());
        output = transaction.transact('install', lib, journal, hookBundle, digest);
        output.sequenceFloor = state.floor;
        try { fs.writeFileSync(enable, 'enabled\n', { flag: 'wx', mode: 384 }); }
        catch (error) { if (error.code !== 'EEXIST') throw error; }
    } else if (action === 'arm-maintenance' || action === 'cancel-maintenance') {
        var maintenance = ota.open(config.ota);
        output = action === 'arm-maintenance' ? maintenance.armMaintenance(boot(), digest) :
            require(path.join(mod, 'stock-startup-waiting-recovery.js')).cancelMaintenance(config, digest);
    } else if (action === 'restore' || action === 'cleanup') {
        var service = ota.open(config.ota);
        output = service.withWriter(function () {
            var current = JSON.parse(fs.readFileSync(stateFile, 'utf8'));
            check(current.phase === 'baseline', 'Complete OTA rollback before restoring the stock SSM entries.');
            service.verifySkillLaunch(path.join(root, 'ota', 'baseline'), boot());
            if (action === 'cleanup') {
                var entry = '/etc/init.d/S78jibo-system-manager';
                var info = fs.lstatSync(entry);
                check(info.isFile() && info.uid === 0 && (info.mode & 64) !== 0 && info.size <= 65536 &&
                    crypto.createHash('sha256').update(fs.readFileSync(entry)).digest('hex') ===
                        'aa5a7f9a6bb15edc4d41d72d76b2614cf3ddc26b568b817799bfa7a0fd5332e8',
                    'Restore and verify the stock S78 entry before removing the Startup hooks.');
            }
            try { fs.unlinkSync(enable); }
            catch (error) { if (error.code !== 'ENOENT') throw error; }
            var result = transaction.transact(action, lib, journal);
            result.sequenceFloor = current.floor;
            return result;
        });
    } else {
        throw new Error('Expected install, arm-maintenance, cancel-maintenance, restore or cleanup.');
    }
    Promise.resolve(output).then(function (result) {
        process.stdout.write(JSON.stringify(result) + '\n');
    }).catch(function (error) {
        console.error(error.message);
        process.exitCode = 1;
    });
} catch (error) {
    console.error(error.message);
    process.exitCode = 1;
}
