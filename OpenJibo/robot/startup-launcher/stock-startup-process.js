'use strict';

var fs = require('fs');
var bootPath = '/proc/sys/kernel/random/boot_id';

function currentBootId() {
    var boot = fs.readFileSync(bootPath, 'utf8').trim();
    if (!/^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/.test(boot) ||
        fs.readlinkSync('/proc/self') !== String(process.pid)) {
        throw new Error('Expected the local Linux process namespace.');
    }
    return boot;
}

function inspect(pid) {
    if (!Number.isInteger(pid) || pid <= 0 || pid > 0x7fffffff) {
        throw new TypeError('Expected a positive Linux PID.');
    }
    var stat;
    try {
        stat = fs.readFileSync('/proc/' + pid + '/stat', 'utf8');
    } catch (error) {
        if (error.code !== 'ENOENT' && error.code !== 'ESRCH') throw error;
        // Procfs may hide a live process. Signal zero checks existence without sending a signal.
        try {
            process.kill(pid, 0);
        } catch (probeError) {
            if (probeError.code === 'ESRCH') return null;
            throw probeError;
        }
        throw new Error('The Startup process exists but its identity could not be read.');
    }
    var endName = stat.lastIndexOf(')');
    var fields = stat.slice(endName + 2).trim().split(/\s+/);
    if (stat.indexOf(pid + ' (') !== 0 || endName < 0 || stat[endName + 1] !== ' ' ||
        !/^[A-Za-z]$/.test(fields[0]) || !/^[0-9]{1,20}$/.test(fields[19] || '')) {
        throw new Error('Unexpected Startup process identity.');
    }
    return { state: fields[0], startTicks: fields[19] };
}

function isLive(identity) {
    return identity && !/^[XZx]$/.test(identity.state);
}

// The SSM launch owner supplies its renderer PID. Procfs alone does not establish ownership.
function pinIfLive(launch, pid) {
    var boot = currentBootId();
    var identity = inspect(pid);
    if (launch.bootId !== boot || currentBootId() !== boot) {
        throw new Error('Could not inspect the Startup renderer in this boot.');
    }
    if (!isLive(identity)) return null;
    return { bootId: boot, launchId: launch.launchId, systemBootId: boot, pid: pid, startTicks: identity.startTicks };
}

function pin(launch, pid) {
    var renderer = pinIfLive(launch, pid);
    if (!renderer) {
        throw new Error('Could not pin a live Startup renderer in this boot.');
    }
    return renderer;
}

function observeExit(pending, cancellation, systemBootId) {
    var launch = pending.invalidatedLaunch;
    var renderer = pending.renderer;
    // This function consumes the persisted pin from the OTA adapter.
    if (!renderer) {
        return Promise.resolve(!cancellation.cancelled && currentBootId() === systemBootId &&
            launch.bootId !== systemBootId ? { bootId: launch.bootId, launchId: launch.launchId,
                systemBootId: systemBootId, previousBootEnded: true } : null);
    }
    if (!/^[0-9]{1,20}$/.test(renderer.startTicks)) return Promise.resolve(null);
    return new Promise(function (resolve, reject) {
        function poll() {
            try {
                if (cancellation.cancelled || currentBootId() !== systemBootId) { resolve(null); return; }
                var identity = launch.bootId === systemBootId ? inspect(renderer.pid) : null;
                // A zombie thread-group leader can outlive active sibling threads.
                if (identity && identity.startTicks === renderer.startTicks) {
                    setTimeout(poll, 25);
                    return;
                }
                if (currentBootId() !== systemBootId) { resolve(null); return; }
                resolve({ bootId: launch.bootId, launchId: launch.launchId, systemBootId: systemBootId,
                    pid: renderer.pid, startTicks: renderer.startTicks, exitObserved: true });
            } catch (error) { reject(error); }
        }
        poll();
    });
}

module.exports = { currentBootId: currentBootId, pin: pin, pinIfLive: pinIfLive, observeExit: observeExit };
