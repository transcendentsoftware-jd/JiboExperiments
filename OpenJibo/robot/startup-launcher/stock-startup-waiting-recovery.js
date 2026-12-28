'use strict';

var waitingHook = require('./stock-startup-waiting-hook.js');
var supervisor = require('./stock-startup-supervisor.js');
var stockProcess = require('./stock-startup-process.js');
var stockOta = require('./stock-startup-ota.js');
var dispatch = require('./stock-startup-ssm-dispatch.js');
var registration = require('./stock-startup-registration.js');
var registryFence = require('./stock-startup-registry-fence.js');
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
        if (!registrationConfigured) throw new Error('Stock Startup rollback requires registration verification.');
        return function () { return dispatch.verifyRestoredRegistration(config, cancellation); };
    };
    var controller = supervisor.open(config.ota, adapter, config.timeoutMs);
    if (!registrationConfigured || config.registryFenceRoot) controller.run = function () {
        return Promise.reject(new Error(config.registryFenceRoot ?
            'Exit fenced maintenance before starting a new Startup trial.' :
            'Stock Startup trial registration is unavailable.'));
    };
    return controller;
}

// Called by the trusted waiting process before its ready handler runs.
function start(config) {
    return open(config).recover(function (selection) {
        if (selection.state !== 'confirmed' || config.skillsServicePort === undefined || config.registryFenceRoot) return selection;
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
    var nativeConfig = config.registryFenceRoot ? registryFence.prepare(config) : null;
    return stockOta.open(config.ota).beforeStartupAdmission(stockProcess.currentBootId(), function (directory) {
        if (!nativeConfig) throw new Error('Prepare the fenced registry before retiring the Startup alias.');
        return registration.retireBeforeAdmission(config.developerSkillRoot, directory);
    }).then(function (receipt) {
        if (nativeConfig) receipt.nativeConfig = nativeConfig;
        return receipt;
    });
}

module.exports = { start: start, open: open, beforeNativeStart: beforeNativeStart };
