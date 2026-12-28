'use strict';

// Stock Node 4 compatible. Use only with a detached copy or an attended,
// independently verified study shell. No network or service operations.
var fs = require('fs');
var path = require('path');
var crypto = require('crypto');
var spawnSync = require('child_process').spawnSync;
var flags = require('constants');

var names = ['skills-main-process.js', 'main-process.js'];
var originals = {
    'skills-main-process.js': '758343d9f4d44cf67e18557cce0c945c7fdd88b80360e263dfcde5ac8e7cb8fc',
    'main-process.js': '5dcad186368b4034ae18d7a1276a3170dc721dccb4e7eb914d22c7df15305888'
};
var hooks = [
    'ssm-startup-health-observer.js', 'ssm-startup-owner-socket.js', 'ssm-startup-waiting-rollback-ipc.js',
    'stock-startup-attended.js',
    'stock-startup-ota.js', 'stock-startup-process.js', 'stock-startup-registration.js',
    'stock-startup-registry-fence.js',
    'stock-startup-renderer-preload.js', 'stock-startup-skill-hook.js', 'stock-startup-skill-launch.js',
    'stock-startup-ssm-dispatch.js', 'stock-startup-study-runner.js', 'stock-startup-supervisor.js',
    'stock-startup-waiting-hook.js', 'stock-startup-waiting-recovery.js', 'waiting-recovery-config.js'
];
var legacyHooks = hooks.filter(function (name) { return name !== 'stock-startup-registry-fence.js'; });

function requireMatch(ok, reason) { if (!ok) throw new Error(reason); }
function sha(bytes) { return crypto.createHash('sha256').update(bytes).digest('hex'); }
function stat(file) {
    try { return fs.lstatSync(file); } catch (error) { if (error.code !== 'ENOENT') throw error; }
}
function regular(info) { return info && info.isFile() && info.nlink === 1 && info.uid === process.getuid(); }
function read(file) {
    var fd = fs.openSync(file, flags.O_RDONLY | flags.O_NOFOLLOW | flags.O_NONBLOCK);
    try {
        var info = fs.fstatSync(fd);
        requireMatch(regular(info) && info.size > 0 && info.size <= 1024 * 1024, 'Unexpected file: ' + path.basename(file));
        var data = new Buffer(info.size);
        var offset = 0;
        while (offset < data.length) {
            var count = fs.readSync(fd, data, offset, data.length - offset, offset);
            requireMatch(count > 0, 'Unexpected end of file.');
            offset += count;
        }
        var last = stat(file);
        requireMatch(regular(last) && info.dev === last.dev && info.ino === last.ino && info.size === last.size &&
            Number(info.mtime) === Number(last.mtime) && Number(info.ctime) === Number(last.ctime),
            'File changed while reading.');
        return { data: data, info: info, digest: sha(data) };
    } finally { fs.closeSync(fd); }
}
function sync(file) {
    var fd = fs.openSync(file, 'r');
    try { fs.fsyncSync(fd); } finally { fs.closeSync(fd); }
}
function atomic(file, bytes, metadata, expected) {
    var tmp = path.join(path.dirname(file), '.study-ota-' + crypto.randomBytes(12).toString('hex'));
    var created = false;
    try {
        fs.writeFileSync(tmp, bytes, {flag: 'wx', mode: 384});
        created = true;
        if (metadata) {
            fs.chownSync(tmp, metadata.uid, metadata.gid);
            fs.chmodSync(tmp, metadata.mode);
        }
        sync(tmp);
        requireMatch(expected === undefined ? !stat(file) : read(file).digest === expected, 'File changed before replacement.');
        fs.renameSync(tmp, file);
        created = false;
        sync(path.dirname(file));
        requireMatch(read(file).digest === sha(bytes), 'Replacement readback failed.');
        if (metadata) {
            var current = stat(file);
            requireMatch(current.uid === metadata.uid && current.gid === metadata.gid &&
                (current.mode & 4095) === metadata.mode, 'Replacement metadata differs.');
        }
    } finally { if (created) fs.unlinkSync(tmp); }
}
function directory(file, privateMode) {
    var info = stat(file);
    requireMatch(info && info.isDirectory() && info.uid === process.getuid() &&
        fs.realpathSync(file) === file && (info.mode & (privateMode ? 63 : 18)) === 0,
        'Expected an owned directory: ' + path.basename(file));
}
function closedSet(value, expected) {
    requireMatch(value && Object.keys(value).sort().join(',') === expected.slice().sort().join(','), 'Unexpected manifest fields.');
    expected.forEach(function (key) {
        requireMatch(typeof value[key] === 'string' && /^[a-f0-9]{64}$/.test(value[key]), 'Invalid manifest hash.');
    });
}
function bootId() { return fs.readFileSync('/proc/sys/kernel/random/boot_id', 'utf8').trim(); }
function verifyStockAdmissionBootEntry() {
    var entry = read('/etc/init.d/S78jibo-system-manager');
    requireMatch((entry.info.mode & 64) !== 0 && entry.info.size <= 65536 &&
        entry.digest === 'aa5a7f9a6bb15edc4d41d72d76b2614cf3ddc26b568b817799bfa7a0fd5332e8',
        'Restore and verify the stock S78 entry before removing the Startup hooks.');
}
function lock(state) {
    var file = path.join(state, '.lock');
    var fd = fs.openSync(file, flags.O_RDWR | flags.O_CREAT | flags.O_NOFOLLOW | flags.O_NONBLOCK, 384);
    try {
        var info = fs.fstatSync(fd);
        requireMatch(regular(info) && info.size === 0 && (info.mode & 63) === 0, 'Unexpected transaction lock.');
        var result = spawnSync('/usr/bin/flock', ['-n', '3'], { stdio: ['ignore', 'ignore', 'ignore', fd], timeout: 5000 });
        requireMatch(result.status === 0, 'Another hook transaction is active or flock is unavailable.');
        return fd;
    } catch (error) { fs.closeSync(fd); throw error; }
}

function transact(action, lib, state, bundle, manifestPin) {
    requireMatch(['install', 'status', 'restore', 'cleanup'].indexOf(action) !== -1, 'Unknown action.');
    directory(lib, false);
    directory(state, true);
    requireMatch(lib !== state && lib.indexOf(state + '/') !== 0 && state.indexOf(lib + '/') !== 0,
        'Keep the recovery journal outside the SSM library.');
    requireMatch(flags.O_NOFOLLOW > 0 && flags.O_NONBLOCK > 0, 'Read-only file guards unavailable.');
    var release = lock(state);
    var journal = path.join(state, 'hook-transaction.json');
    var installed = path.join(lib, 'openjibo-startup-ota');
    try {
        var entry = stat(journal) ? read(journal) : null;
        var plan = entry ? JSON.parse(entry.data.toString('utf8')) : null;
        var manifest;
        var prepared = {};
        if (action === 'install') {
            directory(bundle, true);
            var source = read(path.join(bundle, 'manifest.json'));
            requireMatch(source.digest === manifestPin, 'Hook package manifest pin does not match.');
            manifest = JSON.parse(source.data.toString('utf8'));
            closedSet(manifest.entries, names);
            closedSet(manifest.hooks, hooks);
            directory(path.join(bundle, 'hooks'), true);
            names.concat(hooks).forEach(function (name) {
                var isEntry = names.indexOf(name) !== -1;
                var item = read(path.join(bundle, isEntry ? name : 'hooks/' + name));
                requireMatch(item.digest === (isEntry ? manifest.entries : manifest.hooks)[name], 'Bundle hash differs: ' + name);
                prepared[name] = item.data;
            });
            if (!plan) {
                requireMatch(!stat(installed), 'Hook destination is already occupied.');
                var stock = {};
                names.forEach(function (name) {
                    var live = read(path.join(lib, name));
                    requireMatch(live.digest === originals[name], 'Expected the reviewed stock SSM file: ' + name);
                    stock[name] = { bytes: live.data.toString('base64'), uid: live.info.uid, gid: live.info.gid,
                        mode: live.info.mode & 4095 };
                });
                plan = { lib: lib, manifestPin: manifestPin, manifest: manifest, stock: stock, restoredBoot: null };
                atomic(journal, new Buffer(JSON.stringify(plan)));
                entry = read(journal);
            }
            requireMatch(plan.manifestPin === manifestPin && plan.restoredBoot === null, 'This hook transaction cannot install again.');
        }
        requireMatch(plan && plan.lib === lib && (entry.info.mode & 63) === 0, 'Expected the private recovery journal for this SSM library.');
        closedSet(plan.manifest.entries, names);
        var recordedHooks = action !== 'install' && plan.manifest.hooks &&
            !Object.prototype.hasOwnProperty.call(plan.manifest.hooks, 'stock-startup-registry-fence.js') ?
            legacyHooks : hooks;
        closedSet(plan.manifest.hooks, recordedHooks);
        var current = {};
        names.forEach(function (name) {
            var live = read(path.join(lib, name));
            var original = plan.stock[name];
            requireMatch(sha(new Buffer(original.bytes, 'base64')) === originals[name] &&
                live.info.uid === original.uid && live.info.gid === original.gid && (live.info.mode & 4095) === original.mode &&
                (live.digest === originals[name] || live.digest === plan.manifest.entries[name]),
                'Live SSM entry changed outside the transaction: ' + name);
            current[name] = live.digest;
        });

        function hookFiles(dir) {
            directory(dir, true);
            return fs.readdirSync(dir).map(function (name) {
                requireMatch(recordedHooks.indexOf(name) !== -1 && read(path.join(dir, name)).digest === plan.manifest.hooks[name],
                    'Unexpected hook file: ' + name);
                return name;
            });
        }
        if (action === 'install') {
            if (!stat(installed)) {
                fs.mkdirSync(installed, 448);
                sync(lib);
            }
            var staged = hookFiles(installed);
            hooks.forEach(function (name) {
                if (staged.indexOf(name) === -1) atomic(path.join(installed, name), prepared[name]);
            });
            requireMatch(hookFiles(installed).length === hooks.length, 'Installed hooks are incomplete.');
            names.forEach(function (name) {
                if (current[name] !== plan.manifest.entries[name]) {
                    atomic(path.join(lib, name), prepared[name], plan.stock[name], current[name]);
                }
            });
            return { hooksInstalled: true, serviceRestarted: false };
        }
        if (action === 'restore') {
            names.slice().reverse().forEach(function (name) {
                var original = plan.stock[name];
                if (current[name] !== originals[name]) {
                    atomic(path.join(lib, name), new Buffer(original.bytes, 'base64'), original, current[name]);
                }
            });
            if (!plan.restoredBoot) {
                plan.restoredBoot = bootId();
                atomic(journal, new Buffer(JSON.stringify(plan)), null, entry.digest);
            }
            return { originalEntriesRestored: true, hooksRetainedForRunningProcesses: !!stat(installed) };
        }
        var stockEntries = names.every(function (name) { return current[name] === originals[name]; });
        if (action === 'cleanup') {
            requireMatch(stockEntries && plan.restoredBoot && plan.restoredBoot !== bootId(),
                'Restore the stock entries and observe a later boot before removing hooks.');
            if (stat(installed)) {
                var remaining = hookFiles(installed);
                verifyStockAdmissionBootEntry();
                remaining.forEach(function (name) { fs.unlinkSync(path.join(installed, name)); });
                fs.rmdirSync(installed);
                sync(lib);
            }
            return { originalEntriesRestored: true, hooksRemoved: true, journalRetained: true };
        }
        return { originalEntriesRestored: stockEntries, hooksPresent: !!stat(installed) };
    } finally { fs.closeSync(release); }
}

module.exports = { transact: transact, names: names, hooks: hooks, verifyStockAdmissionBootEntry: verifyStockAdmissionBootEntry };
if (require.main === module) {
    try {
        var args = process.argv.slice(2);
        requireMatch(args.length === (args[0] === 'install' ? 5 : 3),
            'Usage: study-startup-hook-transaction.js ACTION SSM_LIB PRIVATE_JOURNAL_DIR [PRIVATE_BUNDLE MANIFEST_SHA256]');
        console.log(JSON.stringify(transact.apply(null, args)));
    } catch (error) {
        console.error('Study hook transaction stopped: ' + error.message);
        process.exitCode = 1;
    }
}
