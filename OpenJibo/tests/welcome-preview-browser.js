(function () {
    'use strict';

    const byId = (id) => document.getElementById(id);
    const status = () => byId('status').textContent;
    const rehearseRestart = document.currentScript.dataset.scenario === 'restart';
    const phase = (name) => document.documentElement.setAttribute('data-welcome-test', name);
    const assert = (condition) => { if (!condition) throw new Error('Unexpected Welcome state'); };

    async function waitFor(condition) {
        const deadline = Date.now() + 5000;
        while (!condition()) {
            assert(Date.now() < deadline);
            await new Promise((resolve) => setTimeout(resolve, 50));
        }
    }

    function click(id) {
        const target = byId(id);
        assert(target.getClientRects().length > 0 && !target.disabled);
        target.click();
    }

    function clickKey(label) {
        const key = Array.from(byId('keyboard').querySelectorAll('button')).find(
            (button) => !button.hidden && button.textContent === label);
        assert(key && !key.disabled);
        key.click();
    }

    function checkBlockedRecovery() {
        assert(byId('connect').disabled && byId('cancel').disabled && byId('network').disabled &&
            byId('open-qr').disabled && byId('passphrase').disabled && byId('setup-next').hidden &&
            !byId('scan').disabled && byId('scan').textContent === 'Retry recovery');
    }

    async function test() {
        phase('welcome');
        await waitFor(() => document.querySelector('#welcome img').naturalWidth > 0);
        if (rehearseRestart) {
            phase('startup-server-recovery');
            click('rehearse-recovery');
            await waitFor(() => status() === 'Server setup recovery is incomplete. Retry recovery before joining Wi-Fi.');
            checkBlockedRecovery();
            phase('startup-wifi-recovery');
            click('scan');
            await waitFor(() => status() === 'Server setup restored. Wi-Fi recovery is incomplete. Retry recovery before joining Wi-Fi.');
            checkBlockedRecovery();
            phase('startup-baseline-restored');
            click('scan');
        } else {
            click('open-wifi');
        }
        await waitFor(() => status() === 'Choose a network.');
        assert(!byId('connect').disabled && !byId('network').disabled && !byId('open-qr').disabled);

        phase('network-picker');
        click('network');
        const options = byId('network-options');
        const rows = Array.from(options.children);
        assert(rows.length === 23 && rows.every((row) => row.getBoundingClientRect().height >= 52));
        options.scrollTop = options.scrollHeight;
        assert(options.scrollTop > 0 && byId('network-value').textContent === 'Open Jibo Test');
        options.scrollTop = 0;
        rows[2].click();
        assert(options.hidden && byId('network-value').textContent === rows[2].textContent);
        click('connect');
        assert(status() === 'Enter a valid WPA passphrase.');

        phase('qr-and-keyboard');
        const passphrase = byId('passphrase');
        passphrase.value = 'synthetic-draft';
        click('show-password');
        assert(passphrase.type === 'text');
        click('open-qr');
        const qr = byId('qr');
        qr.focus();
        clickKey('Shift');
        clickKey('W');
        clickKey('i');
        assert(qr.value === 'Wi' && passphrase.value === 'synthetic-draft');
        assert(byId('qr-fields').getClientRects().length > 0);
        assert(byId('keyboard').getBoundingClientRect().bottom <= 721);
        const incomplete = 'WIFI:T:WPA;S:Open Jibo Test;P:';
        qr.value = incomplete;
        click('import');
        assert(status().startsWith('Check the Wi-Fi QR text') && document.activeElement === qr);
        assert(qr.value === incomplete && qr.type === 'password' && passphrase.type === 'password');
        assert(passphrase.value === 'synthetic-draft' && byId('network-value').textContent === rows[2].textContent);
        qr.value = incomplete + 'openjibo-demo;;';
        click('import');
        assert(byId('qr-fields').hidden && qr.value === '' && passphrase.type === 'password');
        assert(passphrase.value === 'openjibo-demo' && byId('network-value').textContent === 'Open Jibo Test');
        assert(status() === 'QR details loaded. Select Connect to continue.' && byId('setup-next').hidden);

        phase('network-change');
        click('open-qr');
        qr.value = incomplete;
        click('network');
        rows[1].click();
        assert(passphrase.value === '' && qr.value === '' && status() === 'Choose a network.');
        assert(byId('network-value').textContent === 'Lab Guest' && byId('setup-next').hidden);
        qr.value = incomplete + 'openjibo-demo;;';
        click('import');

        phase('enrollment');
        click('connect');
        await waitFor(() => status().startsWith('Connected to Open Jibo Test'));
        assert(byId('simulate-drop').hidden);
        click('check-handoff');
        await waitFor(() => status() === 'Connected to the setup server.');

        phase('reconnect');
        click('simulate-drop');
        assert(status().startsWith('Reconnecting to the setup server'));
        await waitFor(() => status() === 'Connected to the setup server.');

        phase('server-rollback');
        click('remove-connection');
        await waitFor(() => status() === 'Server rollback is incomplete. The Wi-Fi profile is still active.');
        phase('wifi-rollback');
        click('remove-connection');
        await waitFor(() => status() === 'Server setup restored. Wi-Fi rollback is incomplete.');
        phase('baseline-restored');
        click('remove-connection');
        await waitFor(() => status() === 'Server setup restored. Trial Wi-Fi profile removed.');
        assert(!byId('join').hidden && byId('setup-next').hidden && passphrase.value === '');
        phase('passed');
    }

    test().catch(() => { /* The runner reports the failed phase without dumping the page. */ });
}());
