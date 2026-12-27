'use strict';

var fs = require('fs');
var path = require('path');
var stockOta = require('./stock-startup-ota.js');
var stockProcess = require('./stock-startup-process.js');

function location(developerRoot) {
    if (typeof developerRoot !== 'string' || !path.isAbsolute(developerRoot) || developerRoot === '/' ||
        fs.realpathSync(developerRoot) !== developerRoot) {
        throw new Error('Expected the configured stock developer-skill directory.');
    }
    var info = fs.lstatSync(developerRoot);
    if (!info.isDirectory() || info.uid !== process.getuid() || (info.mode & 18) !== 0) {
        throw new Error('Expected an owner-controlled stock developer-skill directory.');
    }
    return path.join(developerRoot, 'openjibo-startup-ota');
}

function ownedTarget(alias) {
    var info;
    try { info = fs.lstatSync(alias); }
    catch (error) { if (error.code === 'ENOENT') return null; throw error; }
    if (!info.isSymbolicLink() || info.uid !== process.getuid()) {
        throw new Error('Stock Startup registration slot already belongs to another entry.');
    }
    return fs.readlinkSync(alias);
}

function publish(options, developerRoot, directory) {
    var alias = location(developerRoot);
    var phase = stockOta.open(options).verifySkillLaunch(directory, stockProcess.currentBootId());
    if (phase !== 'trial' && phase !== 'confirmed') throw new Error('Expected a selected Startup release to register.');
    var target = ownedTarget(alias);
    if (target === null) fs.symlinkSync(directory, alias, 'dir');
    else if (target !== directory) throw new Error('Stock Startup registration has a different target.');
    return alias;
}

function remove(developerRoot, expectedDirectory) {
    var alias = location(developerRoot);
    var target = ownedTarget(alias);
    if (target === null) return false;
    if (target !== expectedDirectory) throw new Error('Stock Startup registration has a different target.');
    fs.unlinkSync(alias);
    return true;
}

function retireBeforeAdmission(developerRoot, directory) {
    var removed = remove(developerRoot, directory);
    // Persist the removal before the admission record authorizes native start.
    var fd = fs.openSync(developerRoot, 'r');
    try { fs.fsyncSync(fd); } finally { fs.closeSync(fd); }
    return removed;
}

function isAbsent(developerRoot) {
    return ownedTarget(location(developerRoot)) === null;
}

function resolveIndex(options, developerRoot, indexPath) {
    var aliasIndex = path.join(developerRoot, 'openjibo-startup-ota', 'index.html');
    if (indexPath !== aliasIndex) return indexPath;
    var target = ownedTarget(location(developerRoot));
    if (!target || !/^[a-f0-9]{32}\/skill$/.test(path.relative(options.root, target)) ||
        path.resolve(target) !== target || fs.realpathSync(target) !== target) {
        throw new Error('Registered Startup must target the exact private launch directory.');
    }
    return path.join(target, 'index.html');
}

module.exports = { publish: publish, remove: remove, retireBeforeAdmission: retireBeforeAdmission,
    isAbsent: isAbsent, resolveIndex: resolveIndex, location: location };
