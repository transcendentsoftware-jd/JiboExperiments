'use strict';

var http = require('http');
var fs = require('fs');
var path = require('path');
var crypto = require('crypto');

var name = 'openjibo-startup';
var skillPath = '/opt/jibo/Skills/' + name;
var maxReplyBytes = 65536;
var packageHashes = {
    'package.json': '2238dd325b8dd0d42c57ba1ec287a66e53dc58b05995043a8e09a3f9b25b982e',
    'index.html': '241fcd7ecfcd640b5f8f44608574bd47cf50ed8af041b38bf15acb6edec69b06',
    'startup.js': '97bfe271d77c515ab2b03b34c8b807ea55f60eac3e6143227512d293318a4a3f',
    'openjibo-hero.png': '598127eb0e769e93c4f5754bbd9c614bf7ce04b023a9832262db162830fc973d',
};

function verifyPackage(directory, hashes) {
    hashes = hashes || packageHashes;
    if (fs.realpathSync(directory) !== directory || !fs.lstatSync(directory).isDirectory()) {
        throw new Error('Unexpected startup package directory');
    }
    Object.keys(hashes).forEach(function (filename) {
        var member = path.join(directory, filename);
        var stats = fs.lstatSync(member);
        if (!stats.isFile() || stats.size > 65536 ||
            crypto.createHash('sha256').update(fs.readFileSync(member)).digest('hex') !== hashes[filename]) {
            throw new Error('Startup package verification failed: ' + filename);
        }
    });
}

function localRequest(method, port, route, body, timeout, callback) {
    var finished = false;
    function finish(error, value) {
        if (finished) return;
        finished = true;
        clearTimeout(timer);
        callback(error, value);
    }
    var request = http.request({
        hostname: '127.0.0.1', port: port, path: route, method: method, agent: false,
        headers: body ? { 'Content-Type': 'text/plain', 'Content-Length': Buffer.byteLength(body) } : {},
    }, function (response) {
        var chunks = [], bytes = 0;
        response.on('data', function (chunk) {
            bytes += chunk.length;
            if (bytes > maxReplyBytes) {
                request.abort();
                finish(new Error('Local reply exceeded the limit'));
            } else chunks.push(chunk);
        });
        response.on('error', finish);
        response.on('end', function () {
            var value;
            try { value = JSON.parse(Buffer.concat(chunks).toString('utf8')); }
            catch (_) { /* The caller distinguishes unavailable and uncertain replies. */ }
            finish(null, { status: response.statusCode, value: value });
        });
    });
    var timer = setTimeout(function () {
        request.abort();
        finish(new Error('Local request timed out'));
    }, timeout);
    request.on('error', finish);
    request.end(body);
    return function () {
        finished = true;
        clearTimeout(timer);
        request.abort();
    };
}

function registryPort(response) {
    var data = response && response.status === 200 && response.value;
    var records = Array.isArray(data) ? data : data && data.records;
    if (!Array.isArray(records)) return 0;
    var matches = records.filter(function (record) { return record && record.name === 'skills-service'; });
    if (matches.length !== 1 || matches[0].host !== '127.0.0.1') return 0;
    var port = matches[0].port;
    return typeof port === 'number' && port % 1 === 0 && port > 0 && port <= 65535 ? port : 0;
}

function skillRegistered(response, selectedName, selectedPath) {
    var data = response && response.status === 200 && response.value;
    if (!data || !Array.isArray(data.skills)) return false;
    var matches = data.skills.filter(function (record) { return record && record.name === selectedName; });
    return matches.length === 1 && (matches[0].path === selectedPath || matches[0].path === selectedPath + '/');
}

function launchWhenReady(options, callback) {
    var selectedName = options.skillName || name;
    var selectedPath = '/opt/jibo/Skills/' + selectedName;
    var timeout = options.timeoutMs || 30000;
    var pollInterval = options.pollIntervalMs || 250;
    var requestTimeout = options.requestTimeoutMs || 2000;
    var serviceRegistry = options.registryPort || 8181;
    var finished = false, dispatched = false, pollTimer, cancelRequest, cancelObservation;
    var syncReadiness = typeof options.isSsmReady === 'function';
    var asyncReadiness = typeof options.observeSsmReady === 'function';
    if (syncReadiness === asyncReadiness || typeof options.verifyPackage !== 'function') {
        throw new TypeError('A readiness signal and package verifier are required');
    }
    [timeout, pollInterval, requestTimeout].forEach(function (duration) {
        if (!(duration > 0 && duration <= 300000 && duration % 1 === 0)) throw new RangeError('Invalid deadline');
    });
    if (!(serviceRegistry > 0 && serviceRegistry <= 65535 && serviceRegistry % 1 === 0)) {
        throw new RangeError('Invalid registry port');
    }
    var deadline = setTimeout(function () {
        finish(dispatched ? 'launch-uncertain' : 'readiness-timeout');
    }, timeout);

    function finish(outcome) {
        if (finished) return;
        finished = true;
        clearTimeout(deadline);
        clearTimeout(pollTimer);
        if (cancelRequest) cancelRequest();
        if (cancelObservation) cancelObservation();
        callback({ outcome: outcome, launchDispatched: dispatched });
    }

    function request(method, port, route, body, next) {
        cancelRequest = localRequest(method, port, route, body, requestTimeout, function (error, response) {
            cancelRequest = null;
            if (!finished) next(error, response);
        });
    }

    function wait() { pollTimer = setTimeout(poll, pollInterval); }

    function dispatch(port) {
        try { options.verifyPackage(); }
        catch (_) { return finish('package-refused'); }
        dispatched = true;
        request('POST', port, '/launch-dev', JSON.stringify({ command: selectedName }), function (error, response) {
            var result = !error && response.status === 200 && response.value;
            if (result && result.Status === 'OK') finish('launch-acknowledged');
            else if (result && result.Status === 'ERROR') finish('launch-rejected');
            else finish('launch-uncertain');
        });
    }

    function readReady(next) {
        var settled = false;
        function complete(error, ready) {
            if (finished || settled) return;
            settled = true;
            cancelObservation = null;
            if (error) finish('readiness-check-failed');
            else next(ready === true);
        }
        try {
            if (syncReadiness) {
                complete(null, options.isSsmReady());
            } else {
                var cancel = options.observeSsmReady(complete);
                if (!settled && !finished && typeof cancel === 'function') cancelObservation = cancel;
            }
        } catch (error) {
            if (settled) throw error;
            complete(error);
        }
    }

    function poll() {
        if (finished) return;
        readReady(function (ready) {
            if (!ready) return wait();
            request('GET', serviceRegistry, '/registry', '', function (error, response) {
                var port = !error && registryPort(response);
                if (!port) return wait();
                request('GET', port, '/skill/list', '', function (listError, list) {
                    if (listError || !skillRegistered(list, selectedName, selectedPath)) return wait();
                    readReady(function (stillReady) {
                        if (stillReady) dispatch(port);
                        else wait();
                    });
                });
            });
        });
    }

    poll();
}

module.exports = { launchWhenReady: launchWhenReady, verifyPackage: verifyPackage, skillPath: skillPath };

if (require.main === module) {
    if (process.argv.length !== 3 || process.argv[2] !== '--waiting-screen-visible') {
        console.error('Usage: node launcher.js --waiting-screen-visible');
        process.exitCode = 2;
    } else {
        launchWhenReady({
            isSsmReady: function () { return true; },
            verifyPackage: function () { verifyPackage(skillPath); },
        }, function (result) {
            console.log(JSON.stringify(result));
            if (result.outcome !== 'launch-acknowledged') process.exitCode = 1;
        });
    }
}
