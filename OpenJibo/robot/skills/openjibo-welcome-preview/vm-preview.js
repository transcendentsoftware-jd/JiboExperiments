(function () {
    'use strict';

    var demoNetwork = 'Open Jibo Test';
    var networks = [demoNetwork, 'Lab Guest', 'Lab-Guest-Network-With-Long-SSID'];
    for (var number = 1; number <= 20; number += 1) networks.push('VM Wi-Fi Sample ' + number);
    var current;
    var restartRecovery;
    var started = false;
    var profileNumber = 0;
    var adapter = {
        recover: function () {
            if (restartRecovery) {
                if (!restartRecovery.serverRestored) return Promise.reject(new Error('Unexpected Wi-Fi recovery order'));
                if (!restartRecovery.wifiFailed) {
                    restartRecovery.wifiFailed = true;
                    return Promise.reject(new Error('Simulated Wi-Fi recovery failure'));
                }
                restartRecovery = null;
            }
            current = null;
            return Promise.resolve();
        },
        scan: function () {
            if (restartRecovery) return Promise.reject(new Error('Scan attempted before recovery finished'));
            return Promise.resolve(networks);
        },
        begin: function (input) {
            current = { id: ++profileNumber, ssid: input.ssid, polls: 0, error: input.ssid !== demoNetwork ?
                'network-unavailable' : input.passphrase !== 'openjibo-demo' ? 'wrong-passphrase' : null };
            return Promise.resolve(current.id);
        },
        status: function (id) {
            if (!current || current.id !== id) return Promise.reject(new Error('Unknown trial profile'));
            if (current.error) return Promise.resolve({ code: current.error });
            current.polls += 1;
            return Promise.resolve({
                ssid: current.ssid, associated: current.polls >= 2,
                dhcp: current.polls >= 4, ipv4: current.polls >= 4 ? '192.0.2.42' : null,
            });
        },
        remove: function (id) {
            if (notify && !serverRestored) return Promise.reject(new Error('Fixture rollback order changed'));
            if (serverRestored && !wifiFailedOnce) {
                wifiFailedOnce = true;
                return Promise.reject(new Error('Simulated Wi-Fi removal failure'));
            }
            if (current && current.id === id) current = null;
            notify = null;
            serverRestored = false;
            wifiFailedOnce = false;
            rollbackCalls = 0;
            return Promise.resolve();
        },
    };
    var notify;
    var readyTimer;
    var serverRestored = false;
    var wifiFailedOnce = false;
    var rollbackCalls = 0;
    var drop = document.getElementById('simulate-drop');
    var enrollment = {
        recover: function () {
            if (restartRecovery && !restartRecovery.serverRestored) {
                if (!restartRecovery.serverFailed) {
                    restartRecovery.serverFailed = true;
                    return Promise.resolve({ baselineRestored: false });
                }
                restartRecovery.serverRestored = true;
            }
            return Promise.resolve({ baselineRestored: true });
        },
        start: function (checkpoint, report) {
            if (checkpoint.welcomeCheckpoint !== 'wifi-verified') throw new Error('Unverified fixture checkpoint');
            notify = report;
            report('ready');
            drop.hidden = false;
            drop.disabled = false;
        },
        rollback: function () {
            clearTimeout(readyTimer);
            drop.hidden = true;
            rollbackCalls += 1;
            if (rollbackCalls === 1) return Promise.resolve({ baselineRestored: false });
            serverRestored = true;
            return Promise.resolve({ baselineRestored: true });
        },
    };
    drop.addEventListener('click', function () {
        drop.disabled = true;
        notify('reconnecting');
        readyTimer = setTimeout(function () {
            drop.disabled = false;
            notify('ready');
        }, 1200);
    });
    function openWifi(interrupted) {
        if (started) return;
        started = true;
        if (interrupted) restartRecovery = { serverFailed: false, wifiFailed: false, serverRestored: false };
        document.getElementById('welcome').hidden = true;
        document.getElementById('wifi').hidden = false;
        window.mountOpenJiboWifi(adapter, { enrollment: enrollment });
    }
    document.getElementById('open-wifi').addEventListener('click', function () { openWifi(false); });
    document.getElementById('rehearse-recovery').addEventListener('click', function () { openWifi(true); });
}());
