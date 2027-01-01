'use strict';

var evidenceRoot = '/run/openjibo-oobe-wifi';
var helper = '/opt/jibo/Skills/openjibo-welcome/study_wifi_adapter.py';

function error(code) {
    var failure = new Error(code);
    failure.code = code;
    return failure;
}

function createAdapter(invoke, evidence, interrupt, recordProgress) {
    function restored(reply) {
        if (reply.pending !== false && reply.baselineRestored !== true) throw error('rollback-failed');
        return reply;
    }

    return {
        interrupt: interrupt,
        recordProgress: recordProgress,
        recover: function () { return invoke('recover').then(restored); },
        scan: function () {
            return invoke('scan').then(function (reply) {
                if (!Array.isArray(reply.networks)) throw error('scan-failed');
                return reply.networks;
            });
        },
        begin: function (input) {
            return Promise.resolve().then(function () {
                var cursor;
                try { cursor = evidence.cursor(); } catch (_) { /* The join has not reached the helper. */ }
                if (!cursor || typeof cursor.epoch !== 'string' || !/^[a-zA-Z0-9_.-]{1,64}$/.test(cursor.epoch) ||
                    typeof cursor.sequence !== 'number' || cursor.sequence < 0 || cursor.sequence % 1 !== 0) {
                    var unavailable = error('lease-observer-unavailable');
                    unavailable.joinNotStarted = true;
                    throw unavailable;
                }
                return invoke('begin', { ssid: input.ssid, passphrase: input.passphrase, routerCursor: cursor });
            }).then(function (reply) {
                if (!/^openjibo-trial-[0-9a-f]{32}$/.test(reply.trial)) throw error('join-failed');
                return reply.trial;
            });
        },
        status: function (trial, remainingMs) {
            return Promise.resolve().then(function () {
                var lease = evidence.lease(trial);
                return invoke('status', { trial: trial, lease: lease }, remainingMs);
            });
        },
        remove: function (trial) { return invoke('remove', { trial: trial }).then(restored); },
    };
}

function createInvoker(execFile, python, killGraceMs, recordProgress) {
    var active;

    function invoke(action, input, deadline) {
        if (active) return Promise.reject(error('wifi-helper-busy'));
        return new Promise(function (resolve, reject) {
            var limit = Math.max(1, Math.min(deadline || 25000, 25000));
            var operation = {};
            var timer, killTimer, stopping, settled, child, exited;
            active = operation;
            if (recordProgress && action !== 'status') recordProgress('helper-' + action + '-started');

            function release() { if (active === operation) active = null; }
            function settle(failure, reply) {
                if (settled) return;
                settled = true;
                clearTimeout(timer);
                clearTimeout(killTimer);
                if (recordProgress && (action !== 'status' || failure)) {
                    recordProgress('helper-' + action + '-' + (failure || 'ok'));
                }
                if (failure) reject(error(failure));
                else resolve(reply);
            }
            operation.stop = function (reason) {
                if (stopping || settled) return;
                stopping = reason;
                clearTimeout(timer);
                if (exited) {
                    release();
                    settle(reason);
                    return;
                }
                killTimer = setTimeout(function () { settle(reason); }, killGraceMs);
                try { child.kill('SIGKILL'); } catch (_) { /* Keep the operation reserved until exit. */ }
            };
            try {
                child = execFile(python, ['-B', helper, action], {
                    maxBuffer: 16384,
                }, function (failure, stdout) {
                    if (!failure || exited || child.exitCode != null || child.signalCode) release();
                    if (stopping) {
                        if (active !== operation) settle(stopping);
                        return;
                    }
                    var reply;
                    try { reply = JSON.parse(stdout); }
                    catch (_) { settle('wifi-operation-unconfirmed'); return; }
                    if (failure || !reply || reply.error) {
                        settle(reply && reply.error === 'profiles-already-present' ?
                            'profile-exists' : 'wifi-operation-unconfirmed');
                    } else settle(null, reply);
                });
            } catch (_) {
                release();
                settle('wifi-operation-unconfirmed');
                return;
            }
            child.once('exit', function () {
                exited = true;
                if (settled || stopping) release();
                if (stopping) settle(stopping);
            });
            child.once('error', function () {
                if (!child.pid) release();
                settle(stopping || 'wifi-operation-unconfirmed');
            });
            timer = setTimeout(function () { operation.stop('wifi-helper-timeout'); }, limit);
            child.stdin.on('error', function () { /* The subprocess receipt determines the outcome. */ });
            child.stdin.end(input ? JSON.stringify(input) : '');
        });
    }

    return {
        invoke: invoke,
        interrupt: function () { if (active) active.stop('wifi-cancelled'); },
    };
}

function createLocalAdapter() {
    var fs = require('fs');
    var execFile = require('child_process').execFile;
    if (typeof process.getuid !== 'function' || process.getuid() !== 0) throw error('wifi-unavailable');
    var python = ['/usr/bin/python3', '/usr/bin/python2.7', '/usr/bin/python2', '/usr/bin/python'].filter(
        function (path) { return fs.existsSync(path); })[0];
    if (!python) throw error('wifi-unavailable');

    function readEvidence(name) {
        try {
            var directory = fs.lstatSync(evidenceRoot);
            var path = evidenceRoot + '/' + name;
            var file = fs.lstatSync(path);
            if (!directory.isDirectory() || directory.uid !== 0 || (directory.mode & 63) !== 0 ||
                !file.isFile() || file.uid !== 0 || (file.mode & 63) !== 0 || file.size > 2048) {
                throw error('lease-observer-unavailable');
            }
            return JSON.parse(fs.readFileSync(path, 'utf8'));
        } catch (failure) {
            if (failure.code === 'ENOENT') return null;
            throw failure;
        }
    }

    var traceRoot = '/run/openjibo-wifi-trial';
    var tracePath = traceRoot + '/welcome-ui.json';
    var events = [];
    function recordProgress(code) {
        events.push({ time: Date.now(), event: code });
        if (events.length > 24) events.shift();
        try {
            var dir = fs.lstatSync(traceRoot);
            if (!dir.isDirectory() || dir.uid !== 0 || (dir.mode & 63) !== 0) return;
            var scratch = tracePath + '.' + process.pid;
            fs.writeFileSync(scratch, JSON.stringify(events) + '\n', { flag: 'wx', mode: 384 });
            try { fs.renameSync(scratch, tracePath); }
            catch (failure) { fs.unlinkSync(scratch); }
        } catch (_) { /* Diagnostics must not delay recovery when storage is unavailable. */ }
    }

    var worker = createInvoker(execFile, python, 1000, recordProgress);
    return createAdapter(worker.invoke, {
        cursor: function () { return readEvidence('cursor.json'); },
        lease: function (trial) {
            var receipt = readEvidence('ack.json');
            return receipt && receipt.trial === trial ? receipt.lease : null;
        },
    }, worker.interrupt, recordProgress);
}

module.exports = { createAdapter: createAdapter, createInvoker: createInvoker, createLocalAdapter: createLocalAdapter };
