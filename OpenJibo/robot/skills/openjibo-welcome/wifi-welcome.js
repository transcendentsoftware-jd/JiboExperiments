(function () {
    'use strict';

    function bindWelcome(page, mount, createAdapter, enrollment) {
        var open = page.getElementById('open-wifi');
        var notice = page.getElementById('welcome-status');
        open.addEventListener('click', function () {
            var adapter;
            try {
                adapter = createAdapter();
            } catch (_) {
                notice.textContent = 'Local Wi-Fi setup is unavailable.';
                return;
            }
            page.getElementById('welcome').hidden = true;
            page.getElementById('wifi').hidden = false;
            mount(adapter, { deadlineMs: 120000, enrollment: enrollment });
        });
    }

    if (typeof module === 'object' && module.exports) module.exports = bindWelcome;
    if (typeof document === 'object') {
        var enrollment = null;
        var fs = require('fs');
        var bridge = require('/opt/jibo/Skills/openjibo-welcome/wifi-electron.js');
        try {
            fs.lstatSync(bridge.directory);
            enrollment = bridge.createElectronEnrollment();
        } catch (error) {
            if (error.code !== 'ENOENT') enrollment = bridge.createElectronEnrollment();
        }
        bindWelcome(document, window.mountOpenJiboWifi, function () {
            return require('/opt/jibo/Skills/openjibo-welcome/wifi-study-client.js').createLocalAdapter();
        }, enrollment);
    }
}());
