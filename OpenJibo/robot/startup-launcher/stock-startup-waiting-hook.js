'use strict';

var ownerSocket = require('./ssm-startup-owner-socket.js');
var owner = require('./ssm-startup-waiting-rollback-ipc.js');
var displays = new (require('events').EventEmitter)();
var registration;
var initialHold;

// Called from the waiting process for each new stock window. The supervisor
// adapter in that process is the only caller allowed to arm an observation.
function registerWaitingWindow(getWindow, documentUrl) {
    if (typeof getWindow !== 'function' || typeof documentUrl !== 'string' || !/^file:\/\/\/.+/.test(documentUrl)) {
        throw new TypeError('Expected the stock waiting window and its local document.');
    }
    registration = { getWindow: getWindow, documentUrl: documentUrl };
}

function showInitialWaitingWindow(window) {
    var current = registration;
    if (!current || current.getWindow() !== window || current.initialShowReady) return;
    current.initialShowReady = true;
    function show() {
        if (registration !== current || current.getWindow() !== window ||
            (window.isDestroyed && window.isDestroyed())) return;
        window.once('show', function () {
            current.initialShown = true;
            displays.emit('shown', current);
        });
        window.show();
    }
    if (initialHold && initialHold.ready(current, show)) return;
    show();
}

function matchesWindow(active, visible) {
    var window = registration === active && active && active.getWindow();
    var contents = window && window.webContents;
    return !!contents && !(window.isDestroyed && window.isDestroyed()) &&
        !(contents.isDestroyed && contents.isDestroyed()) && contents.getURL() === active.documentUrl &&
        !contents.isLoadingMainFrame() && !contents.isCrashed() && window.isVisible() === visible;
}

function awaitInitialWaiting(timeoutMs) {
    if (!Number.isInteger(timeoutMs) || timeoutMs < 1 || timeoutMs > 30000) {
        throw new TypeError('Expected a bounded stock waiting readiness check.');
    }
    return new Promise(function (resolve, reject) {
        function cleanup() { clearTimeout(timer); displays.removeListener('shown', seen); }
        function seen(active) {
            function isCurrent() { return matchesWindow(active, true); }
            cleanup();
            try {
                if (!isCurrent()) throw new Error('The initial stock waiting document is unavailable.');
                resolve(isCurrent);
            } catch (error) { reject(error); }
        }
        var timer = setTimeout(function () {
            cleanup();
            reject(new Error('Stock waiting screen did not become ready.'));
        }, timeoutMs);
        if (registration && registration.initialShown) seen(registration);
        else displays.once('shown', seen);
    });
}

function holdInitialShow(signal, timeoutMs) {
    if (signal.aborted || initialHold || (registration && registration.initialShowReady)) {
        throw new Error('Stock waiting recovery missed the initial show.');
    }
    var release;
    var ready = new Promise(function (resolve, reject) {
        var show;
        function finish() {
            if (initialHold !== hold) return;
            initialHold = null;
            clearTimeout(timer);
            signal.removeEventListener('abort', finish);
            if (show) show();
            else reject(new Error('Stock waiting recovery expired before the initial show.'));
        }
        var hold = { ready: function (current, display) {
            if (show) return false;
            show = display;
            resolve(current);
            return true;
        } };
        var timer = setTimeout(finish, timeoutMs);
        initialHold = hold;
        release = finish;
        signal.addEventListener('abort', finish);
    });
    return { ready: ready, release: release };
}

function createWaitingAdapter(directory, timeoutMs) {
    if (!Number.isInteger(timeoutMs) || timeoutMs < 1 || timeoutMs > 30000) {
        throw new TypeError('Expected one bounded waiting-window observation.');
    }
    function arm(expected, cancellation, visible, bind, afterReboot) {
        var active = registration;
        var listener;
        var checkWaitingNow;
        var signal = cancellation.signal;
        var hold;
        var allowPreviouslyShown = false;
        var allowInitiallyVisible = !visible && !afterReboot;

        function currentWindow() {
            return registration === active && active ? active.getWindow() : null;
        }

        function close() {
            signal.removeEventListener('abort', close);
            if (listener) listener.close();
        }

        function verifyWindow() {
            if (signal.aborted || (!matchesWindow(active, visible) &&
                !((allowInitiallyVisible || allowPreviouslyShown) && matchesWindow(active, true)))) {
                throw new Error('Stock waiting document is unavailable for the requested transition.');
            }
        }

        return Promise.resolve().then(function () {
            if (afterReboot && active && active.initialShown) {
                // A previous attempt already released the first show. Bind a
                // new observer to this document and verify its live visibility.
                allowPreviouslyShown = true;
            } else if (afterReboot) {
                hold = holdInitialShow(signal, timeoutMs);
                return hold.ready.then(function (current) { active = current; });
            }
        }).then(function () {
            verifyWindow();
            return ownerSocket.listen(directory, timeoutMs);
        }).then(function (endpoint) {
            listener = endpoint;
            signal.addEventListener('abort', close);
            verifyWindow();
            return ownerSocket.connect(endpoint.address, timeoutMs);
        }).then(function (localChannel) {
            try {
                verifyWindow();
                var binding = bind(localChannel, { expected: expected, timeoutMs: timeoutMs,
                    getWaitingWindow: currentWindow, waitingDocumentUrl: active.documentUrl,
                    allowInitiallyVisible: allowInitiallyVisible, allowPreviouslyShown: allowPreviouslyShown });
                if (!visible) checkWaitingNow = binding.isCurrent;
            } catch (error) {
                localChannel.close();
                throw error;
            }
            return listener.peer;
        }).then(function (peer) {
            if (!peer || !peer.connected || signal.aborted) throw new Error('Stock waiting observer connection expired.');
            peer.once('disconnect', close);
            if (checkWaitingNow) peer.checkWaitingNow = function () {
                return !signal.aborted && peer.connected && checkWaitingNow();
            };
            if (hold) hold.release();
            return peer;
        }).catch(function (error) {
            close();
            if (hold) hold.release();
            throw error;
        });
    }

    return {
        armLaunchWaiting: function (expected, cancellation) {
            return arm(expected, cancellation, true, owner.bindStartupLaunchWaitingOwner);
        },
        armRestoreWaiting: function (expected, cancellation) {
            return arm(expected, cancellation, false, owner.bindStartupWaitingOwner,
                expected.bootId !== expected.systemBootId);
        }
    };
}

module.exports = { registerWaitingWindow: registerWaitingWindow, showInitialWaitingWindow: showInitialWaitingWindow,
    awaitInitialWaiting: awaitInitialWaiting, createWaitingAdapter: createWaitingAdapter };
