window.mountOpenJiboWifi = function (adapter, options) {
    'use strict';

    var element = function (id) { return document.getElementById(id); };
    var picker = element('network');
    var networkValue = element('network-value');
    var networkOptions = element('network-options');
    var networks = [];
    var selected = '';
    var passphrase = element('passphrase');
    var keyboard = element('keyboard');
    var notice = element('status');
    var scan = element('scan');
    var cancel = element('cancel');
    var connect = element('connect');
    var form = element('join');
    var heading = element('wifi-title');
    var next = element('setup-next');
    var checkHandoff = element('check-handoff');
    var removeConnection = element('remove-connection');
    var reviewingConnection = false;
    var qr = element('qr');
    var openQr = element('open-qr');
    var qrFields = element('qr-fields');
    var importButton = element('import');
    var showPassword = element('show-password');
    var panel = element('wifi');
    var keyboardField = passphrase;
    var letterRows = ['qwertyuiop', 'asdfghjkl', 'zxcvbnm'];
    var symbolRows = [
        ['1234567890', '!@#$%^&*()', '-_+=.,?/\\:'],
        ['1234567890', '[]{}<>`~|;', '"\'_+=?:!@'],
    ];
    var shifted = false;
    var symbols = false;
    var symbolPage = 0;
    var messages = {
        scanning: 'Looking for networks…',
        networks: 'Choose a network.',
        'no-networks': 'No compatible networks found.',
        'scan-failed': 'Could not scan. Try again.',
        'startup-recovery-failed': 'Setup recovery is incomplete. Retry recovery before joining Wi-Fi.',
        'invalid-network': 'Choose a valid network.',
        'invalid-passphrase': 'Enter a valid WPA passphrase.',
        'lease-observer-unavailable': 'The local DHCP observer is unavailable.',
        'wrong-passphrase': 'The network rejected the passphrase. Edit it and try again.',
        'network-unavailable': 'That network is unavailable.',
        'profile-exists': 'A saved profile already uses that name.',
        'join-failed': 'Could not join. Check the passphrase and try again.',
        'join-timeout': 'Could not join in time. Check the passphrase and try again.',
        'dhcp-timeout': 'Joined Wi-Fi. No DHCP address was received.',
        'rollback-failed': 'Wi-Fi rollback is incomplete. Retry removal or use wired recovery.',
        'obtaining-address': 'Waiting for a verified DHCP lease…',
        'starting-join': 'Starting Wi-Fi…',
        'searching-network': 'Looking for the selected network…',
        'checking-passphrase': 'Checking Wi-Fi credentials…',
        connecting: 'Connecting…',
        'wifi-helper-timeout': 'The Wi-Fi helper stopped responding. Try again.',
        'rolling-back': 'Rolling back Wi-Fi…',
        cancelled: 'Trial profile removed.',
        'checking-handoff': 'Checking the Wi-Fi connection…',
        'server-setup-pending': 'Wi-Fi is ready. Server enrollment is pending.',
        'handoff-wifi-unavailable': 'Wi-Fi could not be verified. Check again or remove the trial profile.',
        'enrollment-starting': 'Starting server enrollment…',
        'enrollment-ready': 'Connected to the setup server.',
        'enrollment-reconnecting': 'Reconnecting to the setup server…',
        'enrollment-stopped': 'The server session stopped. Roll back setup before retrying.',
    };

    function setPickerOpen(open) {
        networkOptions.hidden = !open;
        picker.setAttribute('aria-expanded', open ? 'true' : 'false');
        if (open) networkOptions.scrollTop = 0;
    }

    function chooseNetwork(name) {
        if (selected !== name) {
            clearPassword();
            qr.value = '';
            notice.textContent = messages.networks;
        }
        selected = name;
        networkValue.textContent = name || 'Choose a network';
        Array.prototype.forEach.call(networkOptions.children, function (button) {
            button.setAttribute('aria-pressed', button.textContent === selected ? 'true' : 'false');
        });
    }

    function addNetwork(name) {
        networks.push(name);
        var button = document.createElement('button');
        button.type = 'button';
        button.textContent = name;
        button.addEventListener('click', function () {
            chooseNetwork(name);
            setPickerOpen(false);
            picker.focus();
        });
        networkOptions.appendChild(button);
    }

    function setQrOpen(open) {
        qrFields.hidden = !open;
        openQr.setAttribute('aria-expanded', open ? 'true' : 'false');
        if (!open) {
            qr.value = '';
            keyboardField = passphrase;
        }
    }

    function render(state) {
        if (state.networks) {
            networks = [];
            networkOptions.textContent = '';
            state.networks.forEach(addNetwork);
            chooseNetwork(networks.indexOf(selected) !== -1 ? selected : networks[0] || '');
        }
        if (state.code === 'joined') reviewingConnection = true;
        if (state.code === 'cancelled') reviewingConnection = false;
        var recoveryFailed = state.code === 'startup-recovery-failed';
        var busy = recoveryFailed || reviewingConnection || ['scanning', 'starting-join', 'searching-network', 'checking-passphrase',
            'connecting', 'obtaining-address', 'rolling-back', 'rollback-failed'].indexOf(state.code) !== -1;
        form.hidden = reviewingConnection;
        next.hidden = !reviewingConnection;
        openQr.hidden = reviewingConnection;
        heading.textContent = reviewingConnection ? 'Continue setup' : 'Connect to Wi-Fi';
        checkHandoff.hidden = ['joined', 'checking-handoff', 'server-setup-pending',
            'handoff-wifi-unavailable'].indexOf(state.code) === -1;
        checkHandoff.disabled = state.code === 'checking-handoff';
        checkHandoff.textContent = state.code === 'joined' ? 'Check Wi-Fi for enrollment' : 'Check Wi-Fi again';
        removeConnection.disabled = state.code === 'rolling-back';
        if (state.code === 'joined') removeConnection.textContent = 'Remove trial profile';
        if (state.code === 'enrollment-starting') removeConnection.textContent = 'Roll back setup';
        if (state.code === 'rollback-failed' && reviewingConnection) removeConnection.textContent = 'Retry rollback';
        scan.disabled = busy && !recoveryFailed;
        scan.textContent = recoveryFailed ? 'Retry recovery' : 'Scan again';
        connect.disabled = busy;
        picker.disabled = busy || networks.length === 0;
        openQr.disabled = busy;
        if (busy) {
            setPickerOpen(false);
            setQrOpen(false);
        }
        passphrase.disabled = busy;
        qr.disabled = busy;
        importButton.disabled = busy;
        keyboard.hidden = busy;
        showPassword.disabled = busy;
        if (state.code === 'joined' || state.code === 'cancelled') clearPassword();
        cancel.disabled = !busy || recoveryFailed || state.code === 'scanning' || state.code === 'rolling-back';
        cancel.textContent = state.code === 'joined' || state.code === 'rollback-failed' ? 'Remove trial profile' : 'Cancel';
        notice.textContent = state.code === 'joined' ? 'Connected to ' + state.ssid + ' · ' + state.ipv4 : messages[state.code];
        if (recoveryFailed && state.step === 'enrollment') {
            notice.textContent = 'Server setup recovery is incomplete. Retry recovery before joining Wi-Fi.';
        } else if (recoveryFailed && state.enrollmentRestored) {
            notice.textContent = 'Server setup restored. Wi-Fi recovery is incomplete. Retry recovery before joining Wi-Fi.';
        } else if (state.step === 'enrollment' && state.code === 'rolling-back') {
            notice.textContent = 'Restoring server setup…';
        } else if (state.step === 'enrollment' && state.code === 'rollback-failed') {
            notice.textContent = 'Server rollback is incomplete. The Wi-Fi profile is still active.';
        } else if (state.enrollmentRestored && state.code === 'rollback-failed') {
            notice.textContent = 'Server setup restored. Wi-Fi rollback is incomplete.';
        } else if (state.enrollmentRestored && state.code === 'cancelled') {
            notice.textContent = 'Server setup restored. Trial Wi-Fi profile removed.';
        }
        if (typeof state.secondsRemaining === 'number' && state.code !== 'obtaining-address') {
            notice.textContent += ' ' + state.secondsRemaining + 's left';
        }
    }

    var setup = window.OpenJiboWifi.createSetup(adapter, render, options);
    function key(row, label, activate) {
        var button = document.createElement('button');
        var touch;
        var dragged;
        var lastTouch = 0;
        button.type = 'button';
        button.textContent = label;
        // A tap edits on release, without waiting for a legacy synthesized click.
        button.addEventListener('touchstart', function (event) {
            touch = event.touches.length === 1 ? event.touches[0] : null;
            dragged = false;
        });
        function moved(point) {
            return Math.abs(point.clientX - touch.clientX) > 12 ||
                Math.abs(point.clientY - touch.clientY) > 12;
        }
        button.addEventListener('touchmove', function (event) {
            if (touch && (event.touches.length !== 1 || moved(event.touches[0]))) dragged = true;
        });
        button.addEventListener('touchcancel', function () { touch = null; });
        button.addEventListener('touchend', function (event) {
            var end = event.changedTouches[0];
            var start = touch;
            if (!start || !end || start.identifier !== end.identifier) return;
            var tap = !dragged && !moved(end);
            touch = null;
            event.preventDefault();
            lastTouch = Date.now();
            if (!button.disabled && tap) activate();
        });
        button.addEventListener('mousedown', function (event) { event.preventDefault(); });
        button.addEventListener('click', function (event) {
            if (button.disabled) return;
            // Preserve keyboard/assistive clicks (detail=0) and skip a touch duplicate.
            if (event && event.detail > 0 && Date.now() - lastTouch < 650) return;
            activate();
        });
        row.appendChild(button);
        return button;
    }

    function setKeyboardOpen(open) {
        panel.setAttribute('data-keyboard-open', open ? 'true' : 'false');
    }

    function reveal(visible) {
        var start = passphrase.selectionStart;
        var end = passphrase.selectionEnd;
        passphrase.type = visible ? 'text' : 'password';
        if (typeof start === 'number') passphrase.setSelectionRange(start, end);
        showPassword.textContent = visible ? 'Hide' : 'Show';
        showPassword.setAttribute('aria-pressed', visible ? 'true' : 'false');
        showPassword.setAttribute('aria-label', visible ? 'Hide passphrase' : 'Show passphrase');
    }

    function clearPassword() {
        passphrase.value = '';
        reveal(false);
    }

    function edit(text, backspace) {
        var field = keyboardField;
        var value = field.value;
        var start = typeof field.selectionStart === 'number' ? field.selectionStart : value.length;
        var end = typeof field.selectionEnd === 'number' ? field.selectionEnd : start;
        if (backspace && start === end) start = Math.max(0, start - 1);
        if (value.length - (end - start) + text.length > field.maxLength) return false;
        field.value = value.slice(0, start) + text + value.slice(end);
        field.setSelectionRange(start + text.length, start + text.length);
        return true;
    }

    var characters = document.createElement('div');
    keyboard.appendChild(characters);
    var controls = document.createElement('div');
    controls.className = 'key-row key-controls';
    keyboard.appendChild(controls);
    var shiftKey = key(controls, 'Shift', function () { shifted = !shifted; symbols = false; drawKeys(); });
    var symbolKey = key(controls, 'Symbols', function () {
        symbols = !symbols;
        shifted = false;
        symbolPage = 0;
        drawKeys();
    });
    var moreKey = key(controls, 'More', function () { symbolPage = 1 - symbolPage; drawKeys(); });
    key(controls, 'Space', function () { edit(' ', false); });
    key(controls, 'Delete', function () { edit('', true); });
    key(controls, 'Done', function () { setKeyboardOpen(false); }).className = 'keyboard-done';

    var keyRows = letterRows.map(function () {
        var row = document.createElement('div');
        row.className = 'key-row';
        var buttons = '1234567890'.split('').map(function () {
            var button = key(row, '', function () {
                if (edit(button.textContent, false) && shifted && !symbols) {
                    shifted = false;
                    drawKeys();
                }
            });
            return button;
        });
        characters.appendChild(row);
        return buttons;
    });

    function drawKeys() {
        var rows = symbols ? symbolRows[symbolPage] : letterRows;
        keyRows.forEach(function (buttons, index) {
            var letters = shifted && !symbols ? rows[index].toUpperCase() : rows[index];
            buttons.forEach(function (button, position) {
                button.textContent = letters.charAt(position);
                button.hidden = position >= letters.length;
            });
        });
        shiftKey.setAttribute('aria-pressed', shifted && !symbols ? 'true' : 'false');
        symbolKey.setAttribute('aria-pressed', symbols ? 'true' : 'false');
        moreKey.disabled = !symbols;
        moreKey.setAttribute('aria-pressed', symbols && symbolPage === 1 ? 'true' : 'false');
    }

    drawKeys();
    [passphrase, qr].forEach(function (field) {
        function editField() {
            keyboardField = field;
            setKeyboardOpen(true);
        }
        field.addEventListener('focus', editField);
        field.addEventListener('click', editField);
    });
    showPassword.addEventListener('mousedown', function (event) { event.preventDefault(); });
    showPassword.addEventListener('click', function () { reveal(passphrase.type !== 'text'); });
    picker.addEventListener('click', function () { setPickerOpen(networkOptions.hidden); });
    panel.addEventListener('keydown', function (event) {
        if ((event.key === 'Escape' || event.keyCode === 27) && !networkOptions.hidden) {
            setPickerOpen(false);
            picker.focus();
            event.preventDefault();
        }
    });
    document.addEventListener('click', function (event) {
        if (!networkOptions.hidden && !picker.contains(event.target) && !networkOptions.contains(event.target)) {
            setPickerOpen(false);
        }
    });
    openQr.addEventListener('click', function () {
        setPickerOpen(false);
        var open = qrFields.hidden;
        setQrOpen(open);
        if (open) qr.focus();
    });
    scan.addEventListener('click', function () { clearPassword(); qr.value = ''; setup.scan(); });
    cancel.addEventListener('click', function () { clearPassword(); setup.cancel(); });
    form.addEventListener('submit', function (event) { event.preventDefault(); });
    checkHandoff.addEventListener('click', function () { setup.checkForHandoff(); });
    removeConnection.addEventListener('click', function () { setup.cancel(); });
    connect.addEventListener('click', function () {
        var password = passphrase.value;
        reveal(false);
        if (password) setKeyboardOpen(false);
        qr.value = '';
        setup.join(selected, password);
    });
    importButton.addEventListener('click', function () {
        var input;
        try {
            input = window.OpenJiboWifi.readQr(qr.value);
        } catch (_) {
            reveal(false);
            qr.focus();
            notice.textContent = 'Check the Wi-Fi QR text and try again. Use a visible WPA network.';
            return;
        }
        if (networks.indexOf(input.ssid) === -1) addNetwork(input.ssid);
        picker.disabled = false;
        chooseNetwork(input.ssid);
        passphrase.value = input.passphrase;
        passphrase.setSelectionRange(input.passphrase.length, input.passphrase.length);
        reveal(false);
        setQrOpen(false);
        openQr.focus();
        notice.textContent = 'QR details loaded. Select Connect to continue.';
    });
    setup.scan();
};
