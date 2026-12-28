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

function linuxDevice(major, minor) {
    requireFence(Number.isInteger(major) && major >= 0 && major <= 4095 &&
        Number.isInteger(minor) && minor >= 0 && minor <= 1048575);
    return major * 256 + minor % 256 + Math.floor(minor / 256) * 1048576;
}

function sameInode(first, second) {
    return first.dev === second.dev && first.ino === second.ino;
}

function requireNoMountPrivilege(pid) {
    var status = fs.readFileSync('/proc/' + pid + '/status', 'utf8');
    requireFence(/^NoNewPrivs:[ \t]+1$/m.test(status));
    ['CapInh', 'CapPrm', 'CapEff', 'CapBnd', 'CapAmb'].forEach(function (name) {
        var bits = new RegExp('^' + name + ':[ \\t]+([0-9a-fA-F]{8,16})$', 'm').exec(status);
        requireFence(bits && (parseInt(bits[1].slice(-8), 16) & (1 << 21)) === 0);
    });
}

function mountIdentity(mountInfo, root, rootDevice) {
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
    var device = /^([0-9]+):([0-9]+)$/.exec(record.device);
    requireFence(device && Number(device[1]) === 0);
    // A Linux tmpfs uses an anonymous device with major zero. Bind the mount
    // record to the directory that path lookup currently reaches.
    requireFence(rootDevice === linuxDevice(0, Number(device[2])));
    requireFence(!mounts.some(function (mount) {
        return mount.path.indexOf(root + '/') === 0 ||
            (mount.device === record.device && mount.options.indexOf('ro') === -1);
    }));
    return record.id + ':' + record.device;
}

function nativeConfig(config) {
    requireNoMountPrivilege('self');
    var root = config.registryFenceRoot;
    requireFence(typeof root === 'string' && path.isAbsolute(root) && root !== '/' &&
        path.resolve(root) === root && fs.realpathSync(root) === root);
    var rootInfo = fs.lstatSync(root);
    requireFence(rootInfo.isDirectory() && rootInfo.uid === process.getuid() && (rootInfo.mode & 18) === 0);
    var mount = mountIdentity(fs.readFileSync('/proc/self/mountinfo', 'utf8'), root, rootInfo.dev);
    requireFence(fs.readdirSync(root).sort().join(',') === 'developer,jibo,system-manager.json');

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
        var directory = fs.lstatSync(expected);
        requireFence(Array.isArray(paths[key]) && paths[key].length === 1 && paths[key][0] === expected &&
            directory.isDirectory() && directory.dev === rootInfo.dev && fs.readdirSync(expected).length === 0);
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

function fingerprint(filename, expected) {
    var info = fs.statSync(filename);
    requireFence(info.isFile());
    var fd = fs.openSync(filename, 'r');
    try {
        requireFence(sameInode(info, fs.fstatSync(fd)));
        var hash = crypto.createHash('sha256').update(fs.readFileSync(fd)).digest('hex');
        var current = fs.statSync(filename);
        requireFence(hash === expected && sameInode(info, current) &&
            Number(info.ctime) === Number(current.ctime));
    } finally {
        fs.closeSync(fd);
    }
    return info;
}

function nativeImplementation(config) {
    var approved = config.registryFenceNativeHashes;
    requireFence(approved && /^[0-9a-f]{64}$/.test(approved.manager) &&
        /^[0-9a-f]{64}$/.test(approved.library));
    var manager = fingerprint(managerPath, approved.manager);
    var library = fingerprint(implementationPath, approved.library);
    var identity = [manager, library].map(function (info) {
        return [info.dev, info.ino, info.size, Number(info.ctime)].join(':');
    }).join('/');
    return { manager: manager, library: library, identity: identity };
}

function hasMappedFile(pid, filename, info) {
    return fs.readFileSync('/proc/' + pid + '/maps', 'utf8').split('\n').some(function (mapping) {
        var fields = mapping.trim().split(/\s+/);
        if (fields[4] !== String(info.ino) || fields.slice(5).join(' ') !== filename) return false;
        var device = /^([0-9a-f]+):([0-9a-f]+)$/.exec(fields[3]);
        return device && linuxDevice(parseInt(device[1], 16), parseInt(device[2], 16)) === info.dev;
    });
}

function readsConfig(pid, args, filename, fixtureEmulator, approvedManager) {
    var index = args.length - 4;
    if (args[index] !== managerPath || args[index + 1] !== '-c' ||
        args[index + 2] !== filename || args[index + 3] !== '--daemon') return false;
    var executableLink = '/proc/' + pid + '/exe';
    var executable = fs.readlinkSync(executableLink);
    if (index === 0) return executable === managerPath &&
        sameInode(fs.statSync(executableLink), approvedManager);
    // Only the detached binfmt fixture opts into emulated admission. Check
    // the running emulator's bytes and the mapped guest executable.
    if (index !== 2 || args[1] !== managerPath || !fixtureEmulator ||
        typeof fixtureEmulator.path !== 'string' || !path.isAbsolute(fixtureEmulator.path) ||
        executable !== fixtureEmulator.path || !/^[0-9a-f]{64}$/.test(fixtureEmulator.sha256)) return false;
    fingerprint(executableLink, fixtureEmulator.sha256);
    return hasMappedFile(pid, managerPath, approvedManager);
}

function processUsesConfig(pid, filename, fixtureEmulator, approvedManager) {
    var args = fs.readFileSync('/proc/' + pid + '/cmdline', 'utf8').split('\0');
    if (args[args.length - 1] === '') args.pop();
    return readsConfig(pid, args, filename, fixtureEmulator, approvedManager);
}

function identifyManager(config, filename, approvedManager) {
    var socket = listener(config.systemManagerPort);
    var matches = fs.readdirSync('/proc').filter(function (pid) {
        if (!/^[1-9]\d*$/.test(pid)) return false;
        try {
            return processUsesConfig(pid, filename, config.registryFenceFixtureEmulator, approvedManager) &&
                ownsListener(pid, socket);
        } catch (error) {
            if (error.code === 'ENOENT' || error.code === 'ESRCH' || error.code === 'EACCES') return false;
            throw error;
        }
    });
    requireFence(matches.length === 1);
    return Number(matches[0]);
}

function pinManager(config, filename, pid, implementation) {
    requireNoMountPrivilege(pid);
    var managerRoot = fs.statSync('/proc/' + pid + '/root');
    var ourRoot = fs.statSync('/');
    var boot = stock.currentBootId();
    var before = stock.pin({ bootId: boot }, pid);
    requireFence(sameNamespace(pid, 'mnt') && sameNamespace(pid, 'net') &&
        managerRoot.dev === ourRoot.dev && managerRoot.ino === ourRoot.ino &&
        processUsesConfig(pid, filename, config.registryFenceFixtureEmulator, implementation.manager) &&
        ownsListener(pid, listener(config.systemManagerPort)) && hasMappedFile(pid, implementationPath, implementation.library));
    requireFence(stock.pin({ bootId: boot }, pid).startTicks === before.startTicks);
    return before;
}

function hold(config) {
    var frozen = nativeConfig(config);
    var implementation = nativeImplementation(config);
    var pid = identifyManager(config, frozen.filename, implementation.manager);
    var manager = pinManager(config, frozen.filename, pid, implementation);
    requireFence(nativeImplementation(config).identity === implementation.identity);
    requireFence(nativeConfig(config).identity === frozen.identity);
    return function () {
        var currentManager = pinManager(config, frozen.filename, pid, implementation);
        requireFence(nativeImplementation(config).identity === implementation.identity &&
            currentManager.bootId === manager.bootId && currentManager.pid === manager.pid &&
            currentManager.startTicks === manager.startTicks);
        requireFence(nativeConfig(config).identity === frozen.identity);
    };
}

module.exports = {
    prepare: function (config) {
        nativeImplementation(config);
        return nativeConfig(config).filename;
    },
    hold: hold,
    mountIdentity: mountIdentity
};
