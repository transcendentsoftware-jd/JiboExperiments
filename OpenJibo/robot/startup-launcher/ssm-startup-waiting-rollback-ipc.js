'use strict';

var randomBytes = require('crypto').randomBytes;
var observer = require('./ssm-startup-health-observer.js');
var rollbackProtocol = 'openjibo-startup-waiting-rollback.v1';
var skillProtocol = 'openjibo-startup-skill-health.v1';
var waitingProtocol = 'openjibo-startup-waiting-health.v1';
var nonce = /^[0-9a-f]{32}$/;

function matchesLaunch(expected, message) {
    return message && message.bootId === expected.bootId && message.launchId === expected.launchId &&
        message.systemBootId === expected.systemBootId;
}

function send(channel, message, completed) {
    try {
        if (channel.connected === false) { completed(new Error('Waiting owner IPC disconnected')); return; }
        channel.send(message, completed);
    } catch (error) { completed(error); }
}

// Attach to the waiting window's owner before starting rollback. Use a
// dedicated channel whose peer is the trusted local rollback coordinator.
function bindOwner(channel, options, protocol, observe) {
    var expected = {
        bootId: options.expected.bootId, launchId: options.expected.launchId, systemBootId: options.expected.systemBootId
    };
    var observationId;
    var observing;
    var pending;
    var report;
    var rendererPid;
    var navigationReleased = false;
    var skillWindow = protocol === skillProtocol ? options.getSkillWindow() : null;
    var skillContents = skillWindow && skillWindow.webContents;
    var began = process.hrtime();
    var stopped = false;
    var deadline;
    var observationOptions = protocol === skillProtocol
        ? Object.assign({}, options, { awaitNavigation: true, onRendererPid: function (pid) {
            if (stopped || !navigationReleased || rendererPid) return;
            rendererPid = pid;
            if (observing) reply(observing, 'renderer', { pid: pid });
            flush();
        } }) : options;
    var release = observe(observationOptions, function (observed) {
        report = observed;
        flush();
    });

    function flush() {
        if (pending && report !== undefined && (protocol !== skillProtocol || !report || rendererPid)) {
            var request = pending;
            pending = null;
            replyCurrent(request);
        }
    }

    function replyCurrent(request) {
        reply(request, request.phase, { current: isCurrent() });
    }

    function isCurrent() {
        return !stopped && !expired() && !!report && report.isCurrent() === true;
    }

    function expired() {
        var span = process.hrtime(began);
        return span[0] * 1000 + span[1] / 1000000 >= options.timeoutMs;
    }

    function stop() {
        if (stopped) return;
        stopped = true;
        pending = null;
        clearTimeout(deadline);
        release();
        channel.removeListener('message', receive);
        channel.removeListener('disconnect', stop);
        if (protocol === skillProtocol && options.onStopped) options.onStopped();
    }

    function reply(request, phase, fields) {
        send(channel, Object.assign({
            protocol: protocol, direction: 'reply', phase: phase,
            observationId: observationId, requestId: request.requestId,
            bootId: expected.bootId, launchId: expected.launchId, systemBootId: expected.systemBootId
        }, fields), function (error) { if (error) stop(); });
    }

    function navigate() {
        if (expired() ||
            !skillContents || options.getSkillWindow() !== skillWindow ||
            skillWindow.webContents !== skillContents || ['', 'about:blank'].indexOf(skillContents.getURL()) === -1 ||
            skillContents.isLoadingMainFrame() || skillContents.isCrashed()) {
            throw new Error('The paused Startup window changed or expired.');
        }
        navigationReleased = true;
        options.navigate();
    }

    function receive(message) {
        if (stopped || !matchesLaunch(expected, message) || message.protocol !== protocol ||
            message.direction !== 'request' || typeof message.observationId !== 'string' ||
            !nonce.test(message.observationId) || typeof message.requestId !== 'string' ||
            !nonce.test(message.requestId)) return;

        if (message.phase === 'observe' && !observationId) {
            observationId = message.observationId;
            observing = message;
            if (rendererPid) reply(message, 'renderer', { pid: rendererPid });
            pending = message;
            // Only the first matching observation may release the paused skill window.
            if (protocol === skillProtocol && report === undefined) {
                try { navigate(); }
                catch (_) { report = null; }
            }
            flush();
        } else if (message.observationId === observationId) {
            if (message.phase === 'release') stop();
            else if (message.phase === 'recheck' && report !== undefined) replyCurrent(message);
        }
    }

    channel.on('message', receive);
    channel.on('disconnect', stop);
    deadline = setTimeout(stop, options.timeoutMs);
    stop.isCurrent = isCurrent;
    return stop;
}

// The caller's rollback deadline supplies the AbortSignal for observation,
// recheck, and release. Recheck replies must match their own request ID.
function observeOwner(channel, protocol, receipt) {
    return function (expected, signal, onRendererPid) {
        if (signal.aborted) return Promise.resolve(null);
        var observationId = randomBytes(16).toString('hex');

        function requestMessage(phase) {
            return {
                protocol: protocol, direction: 'request', phase: phase,
                observationId: observationId, requestId: randomBytes(16).toString('hex'),
                bootId: expected.bootId, launchId: expected.launchId, systemBootId: expected.systemBootId
            };
        }

        function release() {
            signal.removeEventListener('abort', release);
            send(channel, requestMessage('release'), function () {});
        }

        function request(phase) {
            if (signal.aborted || channel.connected === false) return Promise.resolve(false);
            var outgoing = requestMessage(phase);
            return new Promise(function (resolve) {
                function stop() { finish(false); }

                function finish(current) {
                    channel.removeListener('message', receive);
                    channel.removeListener('disconnect', stop);
                    channel.removeListener('error', stop);
                    signal.removeEventListener('abort', stop);
                    resolve(current);
                }

                function receive(message) {
                    if (!matchesLaunch(expected, message) || message.protocol !== protocol ||
                        message.direction !== 'reply' ||
                        message.observationId !== observationId || message.requestId !== outgoing.requestId) return;
                    if (message.phase === 'renderer' && phase === 'observe' && onRendererPid) {
                        try { onRendererPid(message.pid); }
                        catch (_) { finish(false); }
                    } else if (message.phase === phase) {
                        finish(message.current === true);
                    }
                }

                channel.on('message', receive);
                channel.on('disconnect', stop);
                channel.on('error', stop);
                signal.addEventListener('abort', stop, { once: true });
                send(channel, outgoing, function (error) { if (error) stop(); });
            });
        }

        signal.addEventListener('abort', release, { once: true });
        return request('observe').then(function (current) {
            if (!current || signal.aborted) return null;
            return Object.assign({}, receipt(expected), {
                isCurrent: function () { return request('recheck'); }
            });
        });
    };
}

module.exports = {
    bindStartupWaitingOwner: function (channel, options) {
        return bindOwner(channel, options, rollbackProtocol, observer.observeRestoredStartupWaiting);
    },
    observeStartupWaitingOwner: function (channel) {
        return observeOwner(channel, rollbackProtocol, function (expected) {
            return { bootId: expected.bootId, launchId: expected.launchId, systemBootId: expected.systemBootId,
                waitingScreenVisible: true, isCurrentNow: channel.checkWaitingNow };
        });
    },
    bindStartupSkillOwner: function (channel, options) {
        if (typeof options.navigate !== 'function') throw new TypeError('Expected a paused skill navigation.');
        return bindOwner(channel, options, skillProtocol, observer.observeStartupSkill);
    },
    observeStartupSkillOwner: function (channel) {
        return observeOwner(channel, skillProtocol, function (expected) {
            return { bootId: expected.bootId, launchId: expected.launchId, skillName: expected.skillName,
                version: expected.version, loadedDirectory: expected.loadedDirectory,
                initDone: true, rendererVisible: true };
        });
    },
    bindStartupLaunchWaitingOwner: function (channel, options) {
        return bindOwner(channel, options, waitingProtocol, observer.observeStartupWaiting);
    },
    observeStartupLaunchWaitingOwner: function (channel) {
        return observeOwner(channel, waitingProtocol, function (expected) {
            return { bootId: expected.bootId, launchId: expected.launchId, waitingScreenHidden: true };
        });
    }
};
