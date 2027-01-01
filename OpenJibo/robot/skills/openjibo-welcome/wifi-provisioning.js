'use strict';

var childProcess = require('child_process');
var readline = require('readline');

// The detached launcher supplies these paths. Renderer input supplies only the
// verified Wi-Fi checkpoint, never a path, credential, or shell command.
function createDetachedEnrollment(config) {
    var args = ['-B', config.helper];
    var target = ['--root', config.root, '--state', config.state];
    var session = null;

    function recover() {
        return new Promise(function (resolve, reject) {
            childProcess.execFile(config.python, args.concat('recover-welcome', target),
                { timeout: 15000, maxBuffer: 4096 }, function (error, stdout) {
                    var receipt;
                    try { receipt = JSON.parse(stdout); } catch (_) {}
                    if (error || !receipt || receipt.baselineRestored !== true) {
                        reject(new Error('Provisioning recovery could not be verified'));
                        return;
                    }
                    resolve({ baselineRestored: true });
                });
        });
    }

    function start(checkpoint, notify) {
        if (session || !checkpoint || checkpoint.welcomeCheckpoint !== 'wifi-verified') {
            return Promise.reject(new Error('Provisioning start refused'));
        }
        return new Promise(function (resolve, reject) {
            var child = childProcess.spawn(config.python, args.concat('enroll-welcome', target,
                ['--input', config.issued, '--node', config.node, '--ca', config.ca]),
                { stdio: ['pipe', 'pipe', 'ignore'] });
            session = child;
            var ready = false;
            var ended = false;
            var expired = false;
            var output = readline.createInterface({ input: child.stdout, terminal: false });
            var timer = setTimeout(function () {
                expired = true;
                reject(new Error('Provisioning readiness timed out'));
            }, 15000);

            function finish() {
                if (ended) return;
                ended = true;
                clearTimeout(timer);
                output.close();
                session = null;
                if (ready) notify('stopped');
                else reject(new Error('Provisioning did not reach readiness'));
            }

            child.on('error', finish);
            child.on('close', finish);
            child.stdin.on('error', function () {
                reject(new Error('Provisioning checkpoint delivery failed'));
            });
            output.on('line', function (line) {
                if (expired) return;
                var message;
                try { message = JSON.parse(line); } catch (_) { return; }
                var state = message && message.routeSession;
                if (state === 'ready') {
                    clearTimeout(timer);
                    ready = true;
                    notify(state);
                    resolve();
                } else if (ready && state === 'reconnecting') {
                    notify(state);
                }
            });
            child.stdin.end('{"welcomeCheckpoint":"wifi-verified"}\n');
        });
    }

    return { start: start, recover: recover, rollback: recover };
}

module.exports = { createDetachedEnrollment: createDetachedEnrollment };
