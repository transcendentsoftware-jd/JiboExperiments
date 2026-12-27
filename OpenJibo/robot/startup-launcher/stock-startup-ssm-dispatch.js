'use strict';

var http = require('http');
var path = require('path');
var registration = require('./stock-startup-registration.js');
var skillLaunch = require('./stock-startup-skill-launch.js');
var stockProcess = require('./stock-startup-process.js');
var skillName = 'openjibo-startup';

function request(port, method, route, body, remaining, status) {
    return new Promise(function (resolve, reject) {
        var timeout = remaining();
        if (timeout < 1) { reject(new Error('Stock SSM dispatch expired.')); return; }
        var timer;
        var req = http.request({ hostname: '127.0.0.1', port: port, method: method, path: route, agent: false,
            headers: body ? { 'Content-Type': 'text/plain', 'Content-Length': Buffer.byteLength(body) } : {} },
        function (response) {
            var chunks = [];
            var size = 0;
            response.on('data', function (chunk) {
                size += chunk.length;
                if (size > 64 * 1024) abort('Stock SSM response is too large.');
                else chunks.push(chunk);
            });
            response.on('error', fail);
            response.on('aborted', function () { fail(new Error('Stock SSM response was interrupted.')); });
            response.on('end', function () {
                clearTimeout(timer);
                if (response.statusCode !== (status || 200)) {
                    var error = new Error('Stock SSM request returned HTTP ' + response.statusCode + '.');
                    if (response.statusCode === 503) error.code = 'SSM_STARTING';
                    reject(error);
                    return;
                }
                if (status === 204) { resolve(); return; }
                try { resolve(JSON.parse(Buffer.concat(chunks).toString('utf8'))); }
                catch (error) { reject(error); }
            });
        });
        function fail(error) { clearTimeout(timer); reject(error); }
        function abort(message) { fail(new Error(message)); req.abort(); }
        req.on('error', fail);
        timer = setTimeout(function () { abort('Stock SSM dispatch expired.'); }, timeout);
        req.end(body);
    });
}

function deadline(port, timeoutMs) {
    if (!Number.isInteger(port) || port < 1 || port > 65535 ||
        !Number.isInteger(timeoutMs) || timeoutMs < 1 || timeoutMs > 30000) {
        throw new TypeError('Expected a local stock skills-service port and a bounded dispatch.');
    }
    var began = process.hrtime();
    return function remaining() {
        var span = process.hrtime(began);
        return timeoutMs - Math.ceil(span[0] * 1000 + span[1] / 1000000);
    };
}

function list(port, remaining) {
    return request(port, 'GET', '/skill/list', undefined, remaining).catch(function (error) {
        if ((error.code !== 'ECONNREFUSED' && error.code !== 'SSM_STARTING') || remaining() <= 50) throw error;
        return new Promise(function (resolve) { setTimeout(resolve, 50); }).then(function () { return list(port, remaining); });
    });
}

function startupRecords(record) {
    if (!record || !Array.isArray(record.skills)) throw new Error('Stock SSM refused the registered skill list.');
    return record.skills.filter(function (skill) { return skill && skill.name === skillName; }).map(function (skill) {
        // Poco can render a directory with a terminal separator. Preserve
        // every other character for the exact candidate path comparison.
        var directory = skill.path;
        if (typeof directory === 'string' && directory.length > 1 && directory.slice(-1) === '/') {
            return Object.assign({}, skill, { path: directory.slice(0, -1) });
        }
        return skill;
    });
}

function requireRegistration(record, directory, alias, allowAbsent, allowRunningStartup) {
    var matches = startupRecords(record);
    if (record.skills.some(function (skill) {
        return skill && skill.running === true && (!allowRunningStartup || skill.name !== skillName);
    }) ||
        !(allowAbsent && matches.length === 0) && (matches.length !== 1 ||
            (matches[0].path !== directory && (!alias || matches[0].path !== alias)) ||
            matches[0].version !== '0.3.1' || typeof matches[0].running !== 'boolean')) {
        throw new Error('Stock SSM must be idle with the exact selected Startup package registered.');
    }
    return matches[0];
}

function launch(port, remaining) {
    return request(port, 'POST', '/launch-dev', JSON.stringify({ command: skillName }), remaining).then(function (response) {
        if (!response || response.Status !== 'OK') throw new Error('Stock SSM did not acknowledge Startup launch.');
    });
}

function launchConfirmed(port, selection, timeoutMs, verify, alias) {
    var remaining = deadline(port, timeoutMs);
    return list(port, remaining).then(function (record) {
        verify(requireRegistration(record, selection.directory, alias, false).path);
        return launch(port, remaining);
    }).then(function () {
        return Object.assign({}, selection, { launchAcknowledged: true });
    });
}

function launchTrial(config, expected, cancellation) {
    var port = config.skillsServicePort;
    var manager = config.systemManagerPort;
    var remaining = deadline(port, config.timeoutMs);
    deadline(manager, config.timeoutMs);
    var directory = expected.loadedDirectory;
    var alias;
    function requireActive() {
        if (cancellation.cancelled) throw new Error('Stock Startup trial dispatch was cancelled.');
    }
    function verifyLink() {
        if (registration.resolveIndex(config.ota, config.developerSkillRoot, path.join(alias, 'index.html')) !==
            path.join(directory, 'index.html')) throw new Error('Stock Startup registration changed before launch.');
    }
    requireActive();
    return list(port, remaining).then(function (record) {
        requireActive();
        requireRegistration(record, directory, registration.location(config.developerSkillRoot), true);
        alias = registration.publish(config.ota, config.developerSkillRoot, directory);
        return request(manager, 'POST', '/skill/refresh', undefined, remaining, 204);
    }).then(function () {
        requireActive();
        return list(port, remaining);
    }).then(function (record) {
        requireActive();
        requireRegistration(record, directory, alias, false);
        verifyLink();
        return launch(port, remaining);
    });
}

function createTrialLauncher(config) {
    deadline(config.skillsServicePort, config.timeoutMs);
    deadline(config.systemManagerPort, config.timeoutMs);
    registration.location(config.developerSkillRoot);
    return skillLaunch.createLaunchAdapter(config.ota.root, config.timeoutMs, function (expected, cancellation) {
        return launchTrial(config, expected, cancellation);
    });
}

function restoreTrial(config, pending, cancellation, exit, waiting) {
    var port = config.skillsServicePort;
    var manager = config.systemManagerPort;
    var remaining = deadline(port, config.timeoutMs);
    deadline(manager, config.timeoutMs);
    var launch = pending.invalidatedLaunch;
    var directory = launch.loadedDirectory;
    var alias = registration.location(config.developerSkillRoot);
    var boot = stockProcess.currentBootId();

    function requireActive() {
        if (cancellation.cancelled || stockProcess.currentBootId() !== boot) {
            throw new Error('Stock Startup rollback is no longer active.');
        }
    }

    function waitForStoppedRegistration() {
        requireActive();
        return list(port, remaining).then(function (record) {
            requireActive();
            var startup = requireRegistration(record, directory, alias, true, true);
            if (!startup || !startup.running) return;
            // Native System Manager can publish the stopped record after the
            // pinned renderer has exited. Keep the alias until it catches up.
            if (remaining() <= 50) throw new Error('Stock Startup registration did not stop before rollback expired.');
            return new Promise(function (resolve) { setTimeout(resolve, 50); })
                .then(waitForStoppedRegistration);
        });
    }

    function requireOwnedTrial() {
        requireActive();
        if (launch.bootId !== boot || !pending.renderer ||
            registration.resolveIndex(config.ota, config.developerSkillRoot, path.join(alias, 'index.html')) !==
                path.join(directory, 'index.html')) {
            throw new Error('Stock SSM no longer owns the pinned Startup trial.');
        }
    }

    function requireOriginalExit(observed) {
        requireActive();
        if (!pending.renderer || !observed || observed.exitObserved !== true || observed.bootId !== launch.bootId ||
            observed.systemBootId !== boot || observed.launchId !== launch.launchId ||
            observed.pid !== pending.renderer.pid || observed.startTicks !== pending.renderer.startTicks) {
            throw new Error('Stock Startup rollback could not prove the original renderer exited.');
        }
    }

    function terminateTrial() {
        // The stock handler returns 204 even when its native terminate fails.
        // A lost response is likewise ambiguous. Exit and the waiting display
        // are verified independently, and the terminate request is sent once.
        return request(port, 'POST', '/terminate', JSON.stringify({ command: skillName }), remaining, 204)
            .catch(function () {});
    }

    return list(port, remaining).then(function (record) {
        requireActive();
        var startup = requireRegistration(record, directory, alias, true, true);
        if (!startup || !startup.running) return;
        requireOwnedTrial();
        var renderer = stockProcess.pinIfLive(launch, pending.renderer.pid);
        // SSM may still report a dead renderer as running. Wait for independent
        // exit proof and the stopped registration without a name-based request.
        if (!renderer) return;
        if (renderer.startTicks !== pending.renderer.startTicks) {
            throw new Error('Stock SSM no longer owns the pinned Startup trial.');
        }
        return terminateTrial();
    }).then(function () { return exit; }).then(function (observed) {
        requireOriginalExit(observed);
        return waitForStoppedRegistration();
    }).then(function () { return waiting; }).then(function (report) {
        requireActive();
        if (!report || report.waitingScreenVisible !== true || typeof report.isCurrent !== 'function') {
            throw new Error('Stock waiting screen has not returned; keeping the trial registration.');
        }
        return list(port, remaining).then(function (record) {
            requireActive();
            requireRegistration(record, directory, alias, true, false);
            return report.isCurrent();
        });
    }).then(function (current) {
        requireActive();
        if (current !== true) throw new Error('Stock waiting screen changed before registration cleanup.');
        // The journal retains the original exit identity until the supervisor
        // confirms the display after refresh. A retry accepts an absent alias or
        // registration and still requires a fresh waiting-screen observation.
        registration.remove(config.developerSkillRoot, directory);
        return request(manager, 'POST', '/skill/refresh', undefined, remaining, 204);
    }).then(function () {
        requireActive();
        return list(port, remaining);
    }).then(function (record) {
        requireActive();
        if (startupRecords(record).length) throw new Error('Stock SSM still reports the rolled-back Startup registration.');
    });
}

module.exports = { launchConfirmed: launchConfirmed, launchTrial: launchTrial, createTrialLauncher: createTrialLauncher,
    restoreTrial: restoreTrial };
