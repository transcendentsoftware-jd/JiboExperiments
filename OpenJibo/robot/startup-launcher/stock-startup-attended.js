'use strict';

var fs = require('fs');
var net = require('net');
var path = require('path');
var crypto = require('crypto');
var flags = require('constants');
var stock = require('./stock-startup-ota.js');
var runner = require('./stock-startup-study-runner.js');
var boot = require('./stock-startup-process.js').currentBootId;
var started = false;

function requireMatch(value, message) {
    if (!value) throw new Error(message);
}

function directory(dir) {
    requireMatch(path.isAbsolute(dir) && fs.realpathSync(dir) === dir, 'Expected a canonical study directory.');
    var info = fs.lstatSync(dir);
    requireMatch(info.isDirectory() && info.uid === process.getuid() && !(info.mode & 63), 'Expected a private study directory.');
    return dir;
}

function read(file, limit) {
    var fd = fs.openSync(file, flags.O_RDONLY | flags.O_NOFOLLOW | flags.O_NONBLOCK);
    try {
        var info = fs.fstatSync(fd);
        requireMatch(info.isFile() && info.nlink === 1 && info.uid === process.getuid() &&
            !(info.mode & 63) && info.size > 0 && info.size <= limit, 'Unexpected study input file.');
        var data = new Buffer(info.size);
        var offset = 0;
        while (offset < data.length) {
            var length = fs.readSync(fd, data, offset, data.length - offset, offset);
            requireMatch(length > 0, 'Study input was truncated.');
            offset += length;
        }
        return data;
    } finally {
        fs.closeSync(fd);
    }
}

function digest(bytes) { return crypto.createHash('sha256').update(bytes).digest('hex'); }
function token() { return crypto.randomBytes(10).toString('hex'); }

function packet(config) {
    var review = config.attended;
    var root = directory(review.packetDirectory);
    var candidate = directory(path.join(root, 'candidate'));
    var metadata = read(path.join(root, 'approval.json'), 4096);
    requireMatch(digest(metadata) === review.approvalSha256, 'Study approval pin does not match.');
    var signature = read(path.join(root, 'approval.sig'), 512);
    var verifier = crypto.createVerify('RSA-SHA256');
    verifier.update(metadata);
    requireMatch(verifier.verify(config.ota.publicKey, signature), 'Study approval signature does not match.');
    var approval = JSON.parse(metadata);
    requireMatch(approval.device === config.ota.device && approval.sequence > review.expectedFloor &&
        approval.expiresAtMs > Date.now(), 'Study approval is expired or ineligible.');
    var files = {};
    stock.fileNames.forEach(function (name) {
        files[name] = read(path.join(candidate, name), 1024 * 1024);
        requireMatch(digest(files[name]) === approval.files[name], 'Study candidate has changed.');
    });
    return { metadata: metadata, signature: signature, files: files };
}

function status(config, includeConfirmedLaunch) {
    var root = directory(config.ota.root);
    var state = JSON.parse(read(path.join(root, 'ota-state.json'), 4096));
    requireMatch(state.schema === 'openjibo.stock-startup-state.v1' && state.device === config.ota.device &&
        Number.isSafeInteger(state.floor) && state.floor >= 0, 'Study journal identity does not match.');
    if (includeConfirmedLaunch) {
        var launch = state.launch;
        requireMatch(state.phase === 'confirmed' && launch && launch.bootId === boot() &&
            typeof launch.launchId === 'string' && /^[0-9a-f]{32}$/.test(launch.launchId) && state.floor > 0,
            'No confirmed Startup launch in the current boot.');
        return { sequence: state.floor, bootId: launch.bootId, launchId: launch.launchId };
    }
    var service = stock.open(config.ota);
    if (state.phase === 'baseline') service.verifySkillLaunch(path.join(root, 'baseline'), boot());
    return { phase: state.phase, sequenceFloor: state.floor };
}

function start(config) {
    if (started || !config.attended) return Promise.resolve();
    started = true;
    var review = config.attended;
    var control = directory(review.controlDirectory);
    requireMatch(Number.isSafeInteger(review.expectedFloor) && review.expectedFloor >= 0 &&
        Number.isInteger(review.observationMs) && review.observationMs >= 1 && review.observationMs <= 30000,
        'Invalid attended study settings.');
    var name = 'study-' + token() + '.sock';
    var address = path.join(control, name);
    requireMatch(Buffer.byteLength(address) <= 107, 'Study socket path is too long.');
    var busy = true;
    var published = false;
    var startupReceipt;
    var startup = Promise.resolve().then(function () {
        if (status(config).phase !== 'baseline') return runner.rollback(config);
    }).then(function (result) {
        if (result && result.state === 'baseline-restored') startupReceipt = result.rollbackEvidence;
        busy = false;
    }, function () { busy = false; });

    function dispatch(command, emit) {
        if (command === 'status') return status(config);
        if (command === 'launch-proof') return status(config, true);
        if (busy) throw new Error('A study operation is already running.');
        if (command === 'rollback') {
            var journal = status(config);
            if (journal.phase === 'baseline') {
                if (startupReceipt && startupReceipt.sequence === journal.sequenceFloor &&
                    startupReceipt.recoveryBootId === boot()) {
                    return { state: 'baseline-restored', journal: journal, rollbackEvidence: startupReceipt };
                }
                return { state: 'baseline' };
            }
        }
        var input;
        if (command === 'run') {
            var before = status(config);
            requireMatch(before.phase === 'baseline' && before.sequenceFloor === review.expectedFloor,
                'Study baseline or sequence floor differs from the approved starting state.');
            input = packet(config);
            startupReceipt = undefined;
        } else {
            requireMatch(command === 'rollback', 'Unknown study command.');
        }
        busy = true;
        return Promise.resolve().then(function () {
            if (command === 'rollback') return runner.rollback(config);
            emit({ watchScreen: true, observationMs: review.observationMs });
            return runner.run(config, input, review.observationMs, emit);
        }).then(function (result) {
            busy = false;
            if (result.state === 'baseline-restored') startupReceipt = result.rollbackEvidence;
            return { state: result.state, journal: status(config), rollbackEvidence: result.rollbackEvidence };
        }, function (error) {
            busy = false;
            throw error;
        });
    }

    var server = net.createServer(function (socket) {
        var line = '';
        var consumed = false;
        socket.setTimeout(4000, function () { socket.destroy(); });
        socket.on('error', function () { socket.destroy(); });
        socket.on('data', function (chunk) {
            if (consumed) return;
            line += chunk.toString('ascii');
            if (line.length > 16) { socket.destroy(); return; }
            if (line.indexOf('\n') < 0) return;
            consumed = true;
            socket.setTimeout(0);
            var command = line.trim();
            function emit(event) {
                if (!socket.destroyed) socket.write(JSON.stringify(event) + '\n');
            }
            Promise.resolve().then(function () { return dispatch(command, emit); }).then(function (result) {
                if (!socket.destroyed) socket.end(JSON.stringify({ result: result }) + '\n');
            }, function (error) {
                if (!socket.destroyed) socket.end(JSON.stringify({ error: error.message }) + '\n');
            });
        });
    });
    return startup.then(function () {
        return new Promise(function (resolve, reject) {
            server.on('error', function (error) { if (!published) reject(error); });
            server.listen(address, function () {
                try {
                    var temp = path.join(control, '.endpoint-' + token());
                    fs.writeFileSync(temp, JSON.stringify({ boot: boot(), name: name }), { flag: 'wx', mode: 384 });
                    fs.renameSync(temp, path.join(control, 'endpoint.json'));
                    published = true;
                    resolve(server);
                } catch (error) {
                    server.close();
                    reject(error);
                }
            });
            server.unref();
        });
    });
}

function request(control, command) {
    requireMatch(['status', 'launch-proof', 'run', 'rollback'].indexOf(command) >= 0,
        'Expected status, launch-proof, run or rollback.');
    var endpoint = JSON.parse(read(path.join(directory(control), 'endpoint.json'), 4096));
    requireMatch(endpoint.boot === boot() && /^study-[0-9a-f]{20}\.sock$/.test(endpoint.name), 'Study SSM endpoint is stale.');
    var address = path.join(control, endpoint.name);
    var info = fs.lstatSync(address);
    requireMatch(info.isSocket() && info.uid === process.getuid(), 'Expected an owned study socket.');
    var client = net.createConnection(address);
    var output = '';
    client.setEncoding('utf8');
    client.setTimeout(100000, function () { client.destroy(new Error('Study response timed out. Check status before retrying.')); });
    client.on('connect', function () { client.write(command + '\n'); });
    client.on('data', function (chunk) {
        output += chunk;
        if (output.length > 8192) {
            client.destroy(new Error('Unexpected study response.'));
            return;
        }
        process.stdout.write(chunk);
    });
    client.on('error', function (error) { console.error(error.message); process.exitCode = 1; });
    client.on('end', function () {
        try {
            var lines = output.trim().split('\n');
            var outcome = JSON.parse(lines[lines.length - 1]);
            if (!outcome.result || outcome.result.state === 'rollback-pending') process.exitCode = 1;
        } catch (_) { process.exitCode = 1; }
    });
}

module.exports = { start: start };
if (require.main === module) {
    try { request(process.argv[2], process.argv[3]); }
    catch (error) { console.error(error.message); process.exitCode = 1; }
}
