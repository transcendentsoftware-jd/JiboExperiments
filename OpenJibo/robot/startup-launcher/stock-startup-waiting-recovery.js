'use strict';

var waitingHook = require('./stock-startup-waiting-hook.js');
var supervisor = require('./stock-startup-supervisor.js');
var stockProcess = require('./stock-startup-process.js');
var stockOta = require('./stock-startup-ota.js');
var dispatch = require('./stock-startup-ssm-dispatch.js');
var registration = require('./stock-startup-registration.js');
var path = require('path');

function hasRegistration(config) {
    if (config.developerSkillRoot === undefined && config.systemManagerPort === undefined) return false;
    function validPort(port) { return Number.isInteger(port) && port > 0 && port <= 65535; }
    if (!config.developerSkillRoot || !validPort(config.systemManagerPort) || !validPort(config.skillsServicePort)) {
        throw new Error('Stock Startup registration requires the developer directory and both service ports.');
    }
    registration.location(config.developerSkillRoot);
    return true;
}

function open(config) {
    var adapter = waitingHook.createWaitingAdapter(config.socketDirectory, config.timeoutMs);
    var registrationConfigured = hasRegistration(config);
    if (registrationConfigured) adapter.startSkillPaused = dispatch.createTrialLauncher(config);
    adapter.restore = function (pending, cancellation) {
        if (registrationConfigured) return function () {
            return dispatch.verifyRestoredRegistration(config, cancellation);
        };
        if (!pending.renderer) throw new Error('Unpinned Startup recovery requires registration verification.');
        if (pending.invalidatedLaunch.bootId === stockProcess.currentBootId()) {
            throw new Error('Stock Startup same-boot recovery requires the configured registration adapter.');
        }
        // The new stock process owns the baseline waiting display. Its first
        // show is released by the arm hook. The supervisor verifies that show
        // and the previous boot's renderer exit independently.
    };
    var controller = supervisor.open(config.ota, adapter, config.timeoutMs);
    if (!registrationConfigured) controller.run = function () {
        return Promise.reject(new Error('Stock Startup trial registration is unavailable.'));
    };
    return controller;
}

// Called by the trusted waiting process before its ready handler runs.
function start(config) {
    return open(config).recover(function (selection) {
        if (selection.state !== 'confirmed' || config.skillsServicePort === undefined) return selection;
        return waitingHook.awaitInitialWaiting(config.timeoutMs).then(function (isCurrent) {
            var alias = config.developerSkillRoot && registration.location(config.developerSkillRoot);
            return dispatch.launchConfirmed(config.skillsServicePort, selection, config.timeoutMs, function (listedPath) {
                if (alias && listedPath === alias && registration.resolveIndex(config.ota, config.developerSkillRoot,
                    path.join(alias, 'index.html')) !== path.join(selection.directory, 'index.html')) {
                    throw new Error('Confirmed Startup registration changed before launch.');
                }
                if (!isCurrent() || stockOta.open(config.ota).verifySkillLaunch(
                    selection.directory, stockProcess.currentBootId()) !== 'confirmed') {
                    throw new Error('Confirmed Startup or the waiting display changed before dispatch.');
                }
            }, alias);
        });
    });
}

// Call only from a boot entry that owns native launch admission. The detached
// runner calls it before starting the stock System Manager; ordinary starts
// must pass through the same entry point.
function beforeNativeStart(config) {
    if (!hasRegistration(config)) throw new Error('Stock Startup maintenance requires registration verification.');
    return stockOta.open(config.ota).beforeStartupAdmission(stockProcess.currentBootId(), function (directory) {
        return registration.retireBeforeAdmission(config.developerSkillRoot, directory);
    });
}

module.exports = { start: start, open: open, beforeNativeStart: beforeNativeStart };
