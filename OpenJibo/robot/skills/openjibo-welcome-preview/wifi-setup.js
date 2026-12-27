(function (root, factory) {
    'use strict';
    var api = factory();
    if (typeof module === 'object' && module.exports) module.exports = api;
    if (root) root.OpenJiboWifi = api;
}(typeof window === 'object' ? window : null, function () {
    'use strict';

    function failure(code) {
        var error = new Error(code);
        error.code = code;
        return error;
    }

    function validSsid(ssid) {
        if (typeof ssid !== 'string' || !ssid || /[\x00-\x1f\x7f]/.test(ssid)) return false;
        try { return encodeURIComponent(ssid).replace(/%[\da-f]{2}/gi, 'x').length <= 32; }
        catch (_) { return false; }
    }

    function credentials(ssid, passphrase) {
        if (!validSsid(ssid)) throw failure('invalid-network');
        if (typeof passphrase !== 'string' || /[^\x20-\x7e]/.test(passphrase) ||
            !(passphrase.length >= 8 && passphrase.length <= 63 ||
                passphrase.length === 64 && !/[^\da-f]/i.test(passphrase))) {
            throw failure('invalid-passphrase');
        }
        return { ssid: ssid, passphrase: passphrase };
    }

    function readQr(text) {
        if (typeof text !== 'string' || text.length > 512 || text.slice(0, 5) !== 'WIFI:' ||
            text.slice(-2) !== ';;') throw failure('invalid-qr');
        var fields = Object.create(null);
        var field = /^([TSPH]):((?:\\[\\;,:"]|[^\\;])*)\;/;
        var rest = text.slice(5, -1);
        while (rest) {
            var match = field.exec(rest);
            if (!match || Object.prototype.hasOwnProperty.call(fields, match[1])) throw failure('invalid-qr');
            fields[match[1]] = match[2].replace(/\\([\\;,:"])/g, '$1');
            rest = rest.slice(match[0].length);
        }
        if (fields.T !== 'WPA' || (fields.H !== undefined && fields.H !== 'false')) {
            throw failure('unsupported-network');
        }
        return credentials(fields.S, fields.P);
    }

    function usableIpv4(value) {
        if (typeof value !== 'string' || !/^\d{1,3}(\.\d{1,3}){3}(?![\s\S])/.test(value)) return false;
        var parts = value.split('.').map(Number);
        return parts.every(function (part) { return part <= 255; }) &&
            parts[0] > 0 && parts[0] !== 127 && parts[0] < 224 &&
            !(parts[0] === 169 && parts[1] === 254);
    }

    function createSetup(adapter, render, options) {
        options = options || {};
        var clock = options.clock || (typeof performance === 'object' && typeof performance.now === 'function' ?
            function () { return performance.now(); } : Date.now);
        var wait = options.wait || function (delay) {
            return new Promise(function (resolve) { setTimeout(resolve, delay); });
        };
        var deadlineMs = options.deadlineMs || 20000;
        var intervalMs = options.intervalMs || 500;
        var rollbackTimeoutMs = options.rollbackTimeoutMs || 30000;
        var enrollment = options.enrollment;
        var recoveryBlocked = !!enrollment;
        var active = null;
        var scanning = false;
        var previousCode;

        function trace(code) {
            if (typeof adapter.recordProgress === 'function') adapter.recordProgress(code);
        }

        function show(code, details) {
            var state = details || {};
            state.code = code;
            if (code !== previousCode) trace('screen-' + code);
            previousCode = code;
            render(state);
            return state;
        }

        function scan() {
            if (active || scanning) return Promise.resolve();
            scanning = true;
            var recoveryStep = enrollment ? 'enrollment' : 'wifi';
            show('scanning');
            return Promise.resolve().then(function () {
                if (!enrollment) return;
                return Promise.resolve(enrollment.recover()).then(function (receipt) {
                    if (!receipt || receipt.baselineRestored !== true) throw failure('startup-recovery-failed');
                });
            }).then(function () {
                recoveryStep = 'wifi';
                return adapter.recover();
            }).then(function () {
                recoveryStep = null;
                recoveryBlocked = false;
                return adapter.scan();
            }).then(function (networks) {
                var names = networks.filter(validSsid).filter(function (ssid, index, list) {
                    return list.indexOf(ssid) === index;
                });
                scanning = false;
                return show(names.length ? 'networks' : 'no-networks', { networks: names });
            }).catch(function () {
                scanning = false;
                recoveryBlocked = !!recoveryStep;
                if (recoveryStep) {
                    return show('startup-recovery-failed', { step: recoveryStep,
                        enrollmentRestored: !!enrollment && recoveryStep === 'wifi' });
                }
                return show('scan-failed');
            });
        }

        function remove(attempt, code) {
            attempt.removing = true;
            attempt.network = null;
            function step() {
                return attempt.enrollmentStarted && !attempt.enrollmentRestored ? 'enrollment' : 'wifi';
            }
            show('rolling-back', { step: step() });
            if (!attempt.rollback) {
                attempt.rollback = Promise.resolve().then(function () {
                    if (step() === 'enrollment') {
                        return attempt.enrollmentStart.then(function () {}, function () {}).then(function () {
                            return enrollment.rollback();
                        }).then(function (receipt) {
                            if (!receipt || receipt.baselineRestored !== true) throw failure('rollback-failed');
                            attempt.enrollmentRestored = true;
                            trace('enrollment-rollback-verified');
                            if (attempt.removing) show('rolling-back', { step: 'wifi' });
                        });
                    }
                }).then(function () {
                    if (attempt.id !== undefined) return adapter.remove(attempt.id);
                    if (attempt.started) return adapter.recover();
                });
                attempt.rollback.catch(function () { attempt.rollback = null; });
            }
            var timer;
            var watchdog = new Promise(function (resolve, reject) {
                timer = setTimeout(function () { reject(failure('rollback-timeout')); }, rollbackTimeoutMs);
            });
            return Promise.race([attempt.rollback, watchdog]).then(function () {
                clearTimeout(timer);
                active = null;
                return show(code, { enrollmentRestored: attempt.enrollmentRestored === true });
            }, function (error) {
                clearTimeout(timer);
                attempt.removing = false;
                attempt.cancelled = false;
                attempt.finished = true;
                if (error && error.code === 'rollback-timeout') trace('rollback-timeout');
                return show('rollback-failed', { step: step(), enrollmentRestored: attempt.enrollmentRestored === true });
            });
        }

        function cancel() {
            if (!active) return Promise.resolve();
            if (active.cancelled || active.removing) return active.done;
            trace('cancel-pressed');
            active.cancelled = true;
            if (active.checking) {
                show('rolling-back');
                if (typeof adapter.interrupt === 'function') adapter.interrupt();
            } else if (active.finished) active.done = remove(active, 'cancelled');
            else {
                show('rolling-back');
                if (typeof adapter.interrupt === 'function') adapter.interrupt();
            }
            return active.done;
        }

        function checkForHandoff() {
            var attempt = active;
            if (!attempt || !attempt.network || attempt.removing || attempt.cancelled || attempt.checking ||
                attempt.enrollmentStarted) {
                return Promise.resolve();
            }
            attempt.checking = true;
            show('checking-handoff');
            attempt.done = Promise.resolve().then(function () {
                if (!attempt.cancelled) return adapter.status(attempt.id, 5000);
            }).then(function (status) {
                return status && status.associated === true && status.ssid === attempt.network &&
                    status.dhcp === true && usableIpv4(status.ipv4);
            }, function () {
                return false;
            }).then(function (verified) {
                attempt.checking = false;
                if (attempt.cancelled) return remove(attempt, 'cancelled');
                if (!verified) return show('handoff-wifi-unavailable');
                if (!enrollment) return show('server-setup-pending');
                attempt.enrollmentStarted = true;
                show('enrollment-starting');
                var reports = { ready: 'enrollment-ready', reconnecting: 'enrollment-reconnecting',
                    stopped: 'enrollment-stopped' };
                attempt.enrollmentStart = Promise.resolve().then(function () {
                    return enrollment.start({ welcomeCheckpoint: 'wifi-verified' }, function (status) {
                        if (active === attempt && !attempt.cancelled && !attempt.removing &&
                            Object.prototype.hasOwnProperty.call(reports, status)) show(reports[status]);
                    });
                });
                return attempt.enrollmentStart.catch(function () {
                    if (active === attempt && !attempt.cancelled && !attempt.removing) show('enrollment-stopped');
                });
            });
            return attempt.done;
        }

        function join(ssid, passphrase) {
            if (active || scanning || recoveryBlocked) return Promise.resolve();
            var input;
            try { input = credentials(ssid, passphrase); }
            catch (error) { return Promise.resolve(show(error.code)); }
            var attempt = { cancelled: false, finished: false };
            active = attempt;
            trace('connect-pressed');
            var deadline = clock() + deadlineMs;
            var associated = false;
            show('starting-join', { ssid: ssid });

            function poll() {
                if (attempt.cancelled) return remove(attempt, 'cancelled');
                if (clock() >= deadline) return remove(attempt, associated ? 'dhcp-timeout' : 'join-timeout');
                return adapter.status(attempt.id, deadline - clock()).then(function (status) {
                    if (attempt.cancelled) return remove(attempt, 'cancelled');
                    if (status.code === 'wrong-passphrase' || status.code === 'network-unavailable') {
                        return remove(attempt, status.code);
                    }
                    associated = status.associated === true && status.ssid === ssid;
                    var hasLease = associated && status.dhcp === true && usableIpv4(status.ipv4);
                    if (clock() >= deadline) return remove(attempt, associated ? 'dhcp-timeout' : 'join-timeout');
                    if (hasLease) {
                        attempt.finished = true;
                        attempt.network = ssid;
                        return show('joined', { ssid: ssid, ipv4: status.ipv4 });
                    }
                    var stage = 'connecting';
                    if (associated) stage = 'obtaining-address';
                    else if (status.wpaState === 'SCANNING') stage = 'searching-network';
                    else if (['AUTHENTICATING', '4WAY_HANDSHAKE', 'GROUP_HANDSHAKE'].indexOf(status.wpaState) !== -1) {
                        stage = 'checking-passphrase';
                    }
                    show(stage, { ssid: ssid, secondsRemaining: Math.ceil((deadline - clock()) / 1000) });
                    return wait(Math.min(intervalMs, deadline - clock())).then(poll);
                });
            }

            attempt.done = Promise.resolve().then(function () {
                if (attempt.cancelled) return;
                attempt.started = true;
                return adapter.begin(input);
            }).then(function (id) {
                input = null;
                if (id === undefined && !attempt.cancelled) throw failure('join-failed');
                attempt.id = id;
                return poll();
            }).catch(function (error) {
                input = null;
                var reason = error && error.code;
                var code = ['profile-exists', 'lease-observer-unavailable', 'wifi-helper-timeout'].indexOf(reason) !== -1 ?
                    reason : 'join-failed';
                trace('join-error-' + code);
                if (error && error.joinNotStarted) {
                    active = null;
                    return show(attempt.cancelled ? 'cancelled' : code);
                }
                return remove(attempt, attempt.cancelled ? 'cancelled' : code);
            });
            return attempt.done;
        }

        return { scan: scan, join: join, cancel: cancel, checkForHandoff: checkForHandoff };
    }

    return { createSetup: createSetup, readQr: readQr };
}));
