(function () {
    'use strict';

    var demoNetwork = 'Open Jibo Test';
    var networks = [demoNetwork, 'Lab Guest', 'Lab-Guest-Network-With-Long-SSID'];
    for (var number = 1; number <= 20; number += 1) networks.push('VM Wi-Fi Sample ' + number);
    var current;
    var profileNumber = 0;
    var adapter = {
        recover: function () { current = null; return Promise.resolve(); },
        scan: function () { return Promise.resolve(networks); },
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
            if (current && current.id === id) current = null;
            return Promise.resolve();
        },
    };
    window.mountOpenJiboWifi(adapter);
}());
