'use strict';

var ota = require('./stock-startup-ota.js');
var proc = require('./stock-startup-process.js');
var owner = require('./ssm-startup-waiting-rollback-ipc.js');

// Only trusted SSM hooks may supply the dedicated owner channels.
// Each arm hook returns its coordinator channel after the owner has bound it.
// The skill host starts with its first navigation paused until its owner is armed.
function open(options, ssm, timeoutMs) {
    var service = ota.open(options);

    function requireActive(cancellation) {
        if (cancellation.cancelled) throw new Error('The Startup OTA operation expired.');
    }

    function activate(launch, pin, cancellation) {
        var expected = Object.freeze(Object.assign({}, launch, { systemBootId: launch.bootId }));
        return Promise.resolve(ssm.armLaunchWaiting(expected, cancellation)).then(function (channel) {
            requireActive(cancellation);
            var waiting = owner.observeStartupLaunchWaitingOwner(channel)(expected, cancellation.signal);
            var skill = Promise.resolve().then(function () {
                requireActive(cancellation);
                return ssm.startSkillPaused(expected, cancellation);
            }).then(function (skillChannel) {
                requireActive(cancellation);
                return owner.observeStartupSkillOwner(skillChannel)(expected, cancellation.signal, function (pid) {
                    requireActive(cancellation);
                    pin(proc.pin(launch, pid));
                });
            });
            return Promise.all([skill, waiting]);
        }).then(function (reports) { return { skill: reports[0], waiting: reports[1] }; });
    }

    function restore(pending, cancellation, systemBootId) {
        if (!pending.renderer && pending.invalidatedLaunch.bootId === systemBootId) return null;
        var expected = Object.freeze(Object.assign({}, pending.invalidatedLaunch, { systemBootId: systemBootId }));
        return Promise.resolve(ssm.armRestoreWaiting(expected, cancellation)).then(function (channel) {
            requireActive(cancellation);
            var waiting = owner.observeStartupWaitingOwner(channel)(expected, cancellation.signal);
            var exit = proc.observeExit(pending, cancellation, systemBootId);
            return Promise.all([exit, waiting, ssm.restore(pending, cancellation, exit, waiting)]);
        }).then(function (reports) {
            return {
                exit: reports[0],
                waiting: reports[1],
                verifyRegistration: reports[2]
            };
        });
    }

    return {
        run: function (packet, afterTrial) {
            return service.withWriter(function () {
                if (options.authorizeTrial) options.authorizeTrial();
                var boot = proc.currentBootId();
                return service.runTrial(packet, boot, { activate: activate, restore: restore }, timeoutMs)
                    .then(function (result) {
                        if (!afterTrial) return result;
                        return afterTrial(result, function () { return service.recover(boot, restore, timeoutMs, true); });
                    });
            });
        },
        recover: function (afterRecovery) {
            return service.withWriter(function () {
                return service.recover(proc.currentBootId(), restore, timeoutMs).then(afterRecovery);
            });
        },
        rollback: function () {
            return service.withWriter(function () {
                return service.recover(proc.currentBootId(), restore, timeoutMs, true);
            });
        }
    };
}

module.exports = { open: open };
