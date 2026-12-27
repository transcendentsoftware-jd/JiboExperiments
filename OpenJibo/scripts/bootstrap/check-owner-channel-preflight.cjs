'use strict';

var fs = require('fs');
var path = require('path');

function numericPid(value) {
    if (!/^[1-9][0-9]{0,9}$/.test(value || '') || Number(value) > 0x7fffffff) {
        throw new Error('Expected a positive Linux PID.');
    }
    return Number(value);
}

function processIdentity(pid) {
    var proc = '/proc/' + pid;
    var stat = fs.readFileSync(proc + '/stat', 'utf8');
    var close = stat.lastIndexOf(')');
    var fields = stat.slice(close + 2).trim().split(/\s+/);
    if (stat.indexOf(pid + ' (') !== 0 || close < 0 || !/^[A-Za-z]$/.test(fields[0]) ||
        /^[XZx]$/.test(fields[0]) || !/^[0-9]+$/.test(fields[19] || '')) {
        throw new Error('Expected a live process identity.');
    }
    return fields[19];
}

function userNamespace(pid) {
    try {
        return fs.readlinkSync('/proc/' + pid + '/ns/user');
    } catch (error) {
        // Older kernels can omit this entry when user namespaces are disabled.
        // Other failures do not establish a shared access context.
        if (error.code !== 'ENOENT') throw error;
        return 'unavailable';
    }
}

function account(pid) {
    var start = processIdentity(pid);
    var status = fs.readFileSync('/proc/' + pid + '/status', 'utf8');
    var uid = /^Uid:\s+([0-9]+)\s+([0-9]+)\s+[0-9]+\s+([0-9]+)$/m.exec(status);
    var credentials = ['Uid', 'Gid', 'Groups', 'CapPrm', 'CapEff'].map(function (field) {
        var match = new RegExp('^' + field + ':([^\\r\\n]*)$', 'm').exec(status);
        if (!match) throw new Error('Process credentials are unavailable.');
        return match[1].trim();
    });
    var processRoot = fs.statSync('/proc/' + pid + '/root');
    var view = userNamespace(pid) + ' ' +
        fs.readlinkSync('/proc/' + pid + '/ns/mnt') + ' ' + processRoot.dev + ':' + processRoot.ino;
    if (!uid || processIdentity(pid) !== start) throw new Error('Process identity changed or is unavailable.');
    return { pid: pid, start: start, real: Number(uid[1]), effective: Number(uid[2]), filesystem: Number(uid[3]),
        credentials: credentials.join('\n'), view: view };
}

function aligned(accountInfo) {
    return accountInfo.real === accountInfo.effective && accountInfo.real === accountInfo.filesystem;
}

function unchanged(before) {
    var after = account(before.pid);
    return before.start === after.start && sameAccessContext(before, after);
}

function sameAccessContext(left, right) {
    return left.credentials === right.credentials && left.view === right.view;
}

function canSearch(directory) {
    try {
        fs.accessSync(directory, 1); // X_OK also requires searching each ancestor.
        return true;
    } catch (_) {
        return false;
    }
}

function inspect(ownerPid, skillPid, directory) {
    if (process.platform !== 'linux' || ownerPid === skillPid || !path.isAbsolute(directory) ||
        fs.readlinkSync('/proc/self') !== String(process.pid) || fs.realpathSync(directory) !== directory) {
        throw new Error('Use two local process IDs and the canonical owner directory in the detached Linux lab.');
    }
    var owner = account(ownerPid);
    var skill = account(skillPid);
    var caller = account(process.pid);
    var info = fs.lstatSync(directory);
    var ancestorSearchVerified = sameAccessContext(caller, owner) && sameAccessContext(caller, skill) &&
        aligned(caller) && canSearch(directory);
    var report = {
        processCredentialsStable: unchanged(owner) && unchanged(skill) && unchanged(caller),
        sameEffectiveUid: owner.effective === skill.effective,
        processCredentialsAligned: aligned(owner) && aligned(skill),
        directoryOwnedByBoth: info.uid === owner.real && info.uid === skill.real,
        directoryIsPrivate: info.isDirectory() && (info.mode & 63) === 0,
        // Creating a Unix socket needs write and search permission on its directory.
        directoryOwnerCanBind: info.isDirectory() && (info.mode & 0o300) === 0o300,
        ancestorSearchVerified: ancestorSearchVerified
    };
    report.directoryAndProcessOwnersCompatible = Object.keys(report).every(function (key) { return report[key]; });
    return report;
}

try {
    if (process.argv.length !== 5) throw new Error('Expected owner PID, skill PID and canonical owner directory.');
    var report = inspect(numericPid(process.argv[2]), numericPid(process.argv[3]), process.argv[4]);
    console.log(JSON.stringify(report));
    if (!report.directoryAndProcessOwnersCompatible) process.exitCode = 2;
} catch (_) {
    console.error('Owner-channel preflight could not read a stable local snapshot. Check the two lab process IDs and owner directory.');
    process.exitCode = 2;
}
