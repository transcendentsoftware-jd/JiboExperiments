'use strict';

var fs = require('fs');
var path = require('path');
var crypto = require('crypto');
var stock = require('./stock-startup-process.js');

var managerPath = '/usr/local/bin/jibo-system-manager';
var implementationPath = '/usr/local/lib/libJiboSystemManager.so';

function requireFence(ok) {
    if (!ok) throw new Error('Stock Startup maintenance registry is not fenced.');
}

function decodeMountPath(value) {
    return value.replace(/\\([0-7]{3})/g, function (_, octal) {
        return String.fromCharCode(parseInt(octal, 8));
    });
}

function mountIdentity(mountInfo, root) {
    var mounts = mountInfo.trim().split('\n').map(function (line) {
        var halves = line.split(' - ');
        var fields = halves[0].split(' ');
        requireFence(halves.length === 2 && fields.length >= 6);
        return { id: fields[0], device: fields[2], subtree: decodeMountPath(fields[3]),
            path: decodeMountPath(fields[4]), options: fields[5].split(','), type: halves[1].split(' ')[0] };
    });
    var matches = mounts.filter(function (mount) { return mount.path === root; });
    requireFence(matches.length === 1);
    var record = matches[0];
    requireFence(record.type === 'tmpfs' && record.subtree === '/' && record.options.indexOf('ro') !== -1);
    requireFence(!mounts.some(function (mount) {
        return mount.path.indexOf(root + '/') === 0 ||
            (mount.device === record.device && mount.options.indexOf('ro') === -1);
    }));
    return record.id + ':' + record.device;
}

function verifyTree(root, device) {
    var directories = [root];
    while (directories.length) {
        var directory = directories.pop();
        fs.readdirSync(directory).forEach(function (name) {
            var file = path.join(directory, name);
            var info = fs.lstatSync(file);
            requireFence(info.dev === device &&
                (info.isDirectory() || info.isFile() && info.nlink === 1));
            if (info.isDirectory()) directories.push(file);
        });
    }
}

function nativeConfig(config, inspectTree) {
    var root = config.registryFenceRoot;
    requireFence(typeof root === 'string' && path.isAbsolute(root) && root !== '/' &&
        path.resolve(root) === root && fs.realpathSync(root) === root);
    var mount = mountIdentity(fs.readFileSync('/proc/self/mountinfo', 'utf8'), root);
    var rootInfo = fs.lstatSync(root);
    requireFence(rootInfo.isDirectory() && rootInfo.uid === process.getuid() && (rootInfo.mode & 18) === 0);
    if (inspectTree) verifyTree(root, rootInfo.dev);

    var filename = path.join(root, 'system-manager.json');
    var info = fs.lstatSync(filename);
    requireFence(info.isFile() && info.nlink === 1 && info.dev === rootInfo.dev && info.size <= 1024 * 1024);
    var bytes = fs.readFileSync(filename);
    var settings = JSON.parse(bytes.toString('utf8'));
    var paths = settings.SystemManager && settings.SystemManager.skill && settings.SystemManager.skill.path;
    requireFence(settings.WebCore && settings.WebCore.serverPort === config.systemManagerPort && paths &&
        Object.keys(paths).sort().join(',') === 'devs,jibo');
    ['devs', 'jibo'].forEach(function (key) {
        var expected = path.join(root, key === 'devs' ? 'developer' : 'jibo');
        requireFence(Array.isArray(paths[key]) && paths[key].length === 1 && paths[key][0] === expected &&
            fs.lstatSync(expected).isDirectory());
    });
    return { filename: filename, identity: mount + ':' + rootInfo.ino + ':' +
        crypto.createHash('sha256').update(bytes).digest('hex') };
}

function listener(port) {
    var hex = ('0000' + port.toString(16).toUpperCase()).slice(-4);
    var matches = fs.readFileSync('/proc/net/tcp', 'utf8').split('\n').filter(function (line) {
        var fields = line.trim().split(/\s+/);
        return (fields[1] === '00000000:' + hex || fields[1] === '0100007F:' + hex) && fields[3] === '0A';
    });
    requireFence(matches.length === 1);
    return 'socket:[' + matches[0].trim().split(/\s+/)[9] + ']';
}

function sameNamespace(pid, namespace) {
    return fs.readlinkSync('/proc/' + pid + '/ns/' + namespace) === fs.readlinkSync('/proc/self/ns/' + namespace);
}

function ownsListener(pid, socket) {
    var directory = '/proc/' + pid + '/fd';
    return fs.readdirSync(directory).some(function (fd) {
        try { return fs.readlinkSync(path.join(directory, fd)) === socket; }
        catch (error) { if (error.code !== 'ENOENT') throw error; return false; }
    });
}

function nativeImplementation(config, inspectBytes) {
    var approved = config.registryFenceNativeHashes;
    requireFence(approved && /^[0-9a-f]{64}$/.test(approved.manager) &&
        /^[0-9a-f]{64}$/.test(approved.library));
    function fingerprint(filename, expected) {
        var info = fs.statSync(filename);
        requireFence(info.isFile());
        if (inspectBytes) {
            requireFence(crypto.createHash('sha256').update(fs.readFileSync(filename)).digest('hex') === expected);
        }
        return [info.dev, info.ino, info.size, Number(info.ctime)].join(':');
    }
    return [fingerprint(managerPath, approved.manager), fingerprint(implementationPath, approved.library)].join('/');
}

function hasNativeLibrary(pid) {
    var info = fs.statSync(implementationPath);
    return fs.readFileSync('/proc/' + pid + '/maps', 'utf8').split('\n').some(function (mapping) {
        var fields = mapping.trim().split(/\s+/);
        return fields[4] === String(info.ino) && fields.slice(5).join(' ') === implementationPath;
    });
}

function readsConfig(pid, args, filename, fixtureEmulator) {
    var index = args.length - 4;
    if (args[index] !== managerPath || args[index + 1] !== '-c' ||
        args[index + 2] !== filename || args[index + 3] !== '--daemon') return false;
    var executable = fs.readlinkSync('/proc/' + pid + '/exe');
    if (index === 0) return executable === managerPath;
    // The offline ARM fixture uses binfmt preserve-argv0. Require the exact
    // explicitly configured emulator and the duplicated native argv0.
    return index === 2 && args[1] === managerPath && typeof fixtureEmulator === 'string' &&
        path.isAbsolute(fixtureEmulator) && executable === fixtureEmulator;
}

function processUsesConfig(pid, filename, fixtureEmulator) {
    var args = fs.readFileSync('/proc/' + pid + '/cmdline', 'utf8').split('\0');
    if (args[args.length - 1] === '') args.pop();
    return readsConfig(pid, args, filename, fixtureEmulator);
}

function identifyManager(config, filename) {
    var socket = listener(config.systemManagerPort);
    var matches = fs.readdirSync('/proc').filter(function (pid) {
        if (!/^[1-9]\d*$/.test(pid)) return false;
        try {
            return processUsesConfig(pid, filename, config.registryFenceFixtureEmulator) && ownsListener(pid, socket);
        } catch (error) {
            if (error.code === 'ENOENT' || error.code === 'ESRCH' || error.code === 'EACCES') return false;
            throw error;
        }
    });
    requireFence(matches.length === 1);
    return Number(matches[0]);
}

function pinManager(config, filename, pid) {
    var managerRoot = fs.statSync('/proc/' + pid + '/root');
    var ourRoot = fs.statSync('/');
    var boot = stock.currentBootId();
    var before = stock.pin({ bootId: boot }, pid);
    requireFence(sameNamespace(pid, 'mnt') && sameNamespace(pid, 'net') &&
        managerRoot.dev === ourRoot.dev && managerRoot.ino === ourRoot.ino &&
        processUsesConfig(pid, filename, config.registryFenceFixtureEmulator) &&
        ownsListener(pid, listener(config.systemManagerPort)) && hasNativeLibrary(pid));
    requireFence(stock.pin({ bootId: boot }, pid).startTicks === before.startTicks);
    return before;
}

function hold(config) {
    var frozen = nativeConfig(config, true);
    var implementation = nativeImplementation(config, true);
    var pid = identifyManager(config, frozen.filename);
    var manager = pinManager(config, frozen.filename, pid);
    return function () {
        var current = nativeConfig(config, false);
        var currentManager = pinManager(config, current.filename, pid);
        requireFence(current.identity === frozen.identity && nativeImplementation(config, false) === implementation &&
            currentManager.bootId === manager.bootId && currentManager.pid === manager.pid &&
            currentManager.startTicks === manager.startTicks);
    };
}

module.exports = {
    prepare: function (config) {
        nativeImplementation(config, true);
        return nativeConfig(config, true).filename;
    },
    hold: hold,
    mountIdentity: mountIdentity
};
