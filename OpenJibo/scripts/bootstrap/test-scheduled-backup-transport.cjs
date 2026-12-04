'use strict';

var assert = require('assert');
var crypto = require('crypto');
var fs = require('fs');
var https = require('https');
var os = require('os');
var path = require('path');
var spawn = require('child_process').execFileSync;
var transport = require('./scheduled-backup-transport').createScheduledBackupTransport;
var backup = require('./scheduled-backup-client');

var id = '1767daa7-057a-4688-8fe6-816ac0645eb0';
var access = 'synthetic-access';
var secret = 'synthetic-test-signing-material';
var token = new Array(65).join('a');
var bytes = Buffer.from([0, 5, 99, 255]);
var manifest = { uploadId: id, bytes: bytes.length, sha256: hash(bytes) };
var temp = fs.realpathSync(os.tmpdir());
var root = fs.mkdtempSync(path.join(temp, 'openjibo-backup-wire-'));
var key = path.join(root, 'fixture-key.pem');
var cert = path.join(root, 'fixture-cert.pem');
spawn('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-days', '1', '-keyout', key,
    '-out', cert, '-subj', '/CN=127.0.0.1', '-addext', 'subjectAltName=IP:127.0.0.1'], { stdio: 'ignore' });

var stateRoot = path.join(root, 'state');
fs.mkdirSync(stateRoot, 448);
var readyRoot = path.join(root, 'ready');
fs.mkdirSync(readyRoot, 448);
var readyArchive = path.join(readyRoot, id + '.archive');
var mode = 'accept';
var observations = [];
var fixtureError;

function hash(body) { return crypto.createHash('sha256').update(body).digest('hex'); }

function validateSignature(request, body, target) {
    var h = request.headers;
    assert.strictEqual(request.method, 'POST');
    assert.strictEqual(request.url, '/');
    assert.strictEqual(h['x-amz-target'], target);
    assert.strictEqual(h['x-amz-content-sha256'], hash(body));
    var date = h['x-amz-date'];
    assert.ok(/^\d{8}T\d{6}Z$/.test(date));
    var scope = date.slice(0, 8) + '/api/jibo/aws4_request';
    var fields = ['host', 'x-amz-content-sha256', 'x-amz-date', 'x-amz-target'];
    var canonical = 'POST\n/\n\n' + fields.map(function (field) { return field + ':' + h[field]; }).join('\n') +
        '\n\n' + fields.join(';') + '\n' + hash(body);
    var signingKey = [date.slice(0, 8), 'api', 'jibo', 'aws4_request'].reduce(function (k, stage) {
        return crypto.createHmac('sha256', k).update(stage).digest();
    }, 'AWS4' + secret);
    var signature = crypto.createHmac('sha256', signingKey).update('AWS4-HMAC-SHA256\n' + date +
        '\n' + scope + '\n' + hash(canonical)).digest('hex');
    assert.strictEqual(h.authorization, 'AWS4-HMAC-SHA256 Credential=' + access + '/' + scope +
        ', SignedHeaders=' + fields.join(';') + ', Signature=' + signature);
}

var server = https.createServer({ key: fs.readFileSync(key), cert: fs.readFileSync(cert) },
    function (request, response) {
        var chunks = [];
        request.on('data', function (chunk) { chunks.push(chunk); });
        request.on('end', function () {
            try {
                var body = Buffer.concat(chunks);
                if (request.method === 'PUT') {
                    observations.push('upload');
                    assert.strictEqual(request.url, '/v1/robot-backup/uploads/' + id);
                    assert.strictEqual(request.headers.authorization, 'Bearer ' + token);
                    assert.strictEqual(request.headers['content-length'], String(bytes.length));
                    assert.ok(body.equals(bytes));
                    assert.strictEqual(hash(body), manifest.sha256);
                    response.end(JSON.stringify(manifest));
                } else if (request.headers['x-amz-target'] === 'OpenJiboBackup_1.Poll') {
                    observations.push('poll');
                    validateSignature(request, body, 'OpenJiboBackup_1.Poll');
                    assert.strictEqual(body.length, 0);
                    if (mode === 'deadline') return;
                    if (mode === 'excessive') return response.end(new Array(5001).join(' '));
                    if (mode === 'idle') response.statusCode = 204;
                    response.end(mode === 'idle' ? '' : JSON.stringify({ uploadId: id }));
                } else {
                    observations.push('authorize');
                    validateSignature(request, body, 'OpenJiboBackup_1.AuthorizeUpload');
                    assert.deepStrictEqual(JSON.parse(body.toString('utf8')), manifest);
                    if (mode === 'redirect') {
                        response.writeHead(307, { Location: 'https://elsewhere.invalid/' });
                        return response.end();
                    }
                    response.end(JSON.stringify({ uploadToken: mode === 'bad-grant' ? 'malformed' : token }));
                }
            } catch (error) {
                fixtureError = error;
                response.statusCode = 500;
                response.end();
            }
        });
    });

function refuses(operation, pattern) {
    return Promise.resolve().then(operation).then(function () {
        throw new Error('Expected the backup transport to refuse.');
    }, function (error) { assert.ok(pattern.test(error.message), error.message); });
}

function client(timeoutMs) {
    return transport({ origin: 'https://127.0.0.1:' + server.address().port,
        accessKey: access, secretKey: secret, ca: fs.readFileSync(cert), timeoutMs: timeoutMs });
}

function cleanup(error) {
    server.close(function () {
        var spool = path.join(root, 'detached.bin');
        if (fs.existsSync(spool)) fs.unlinkSync(spool);
        if (fs.existsSync(readyArchive)) fs.unlinkSync(readyArchive);
        fs.rmdirSync(readyRoot);
        var attempted = path.join(stateRoot, id);
        if (fs.existsSync(attempted) && fs.readdirSync(attempted).length === 0) fs.rmdirSync(attempted);
        fs.rmdirSync(stateRoot);
        fs.unlinkSync(key);
        fs.unlinkSync(cert);
        fs.rmdirSync(root);
        if (fixtureError || error) {
            console.error(fixtureError || error);
            process.exitCode = 1;
        } else {
            console.log(JSON.stringify({ casesPassed: 6, loopbackTls: true, robotContacted: false, externalStorageContacted: false }));
        }
    });
}

server.listen(0, '127.0.0.1', function () {
    var adapters = client(3000);
    var detached = path.join(root, 'detached.bin');
    fs.writeFileSync(detached, bytes, { mode: 384 });
    var pending = Object.assign({ archivePath: detached }, manifest);
    backup.runScheduledBackupOnce({
        anonymousSpool: process.platform === 'linux',
        stateRoot: stateRoot, maximumBytes: bytes.length,
        poll: adapters.poll, upload: adapters.upload,
        capture: function (uploadId) {
            return backup.publishDetachedBackupArchive({
                archiveFile: detached, readyRoot: readyRoot, uploadId: uploadId, maximumBytes: bytes.length
            }).then(function (published) {
                assert.deepStrictEqual(published.receipt, manifest);
                return backup.openDetachedBackupCapture(published.archivePath, published.receipt);
            });
        }
    }).then(function (result) {
        assert.strictEqual(result.status, 'uploaded');
        assert.deepStrictEqual(observations, ['poll', 'authorize', 'upload']);
        mode = 'idle';
        return adapters.poll();
    }).then(function (result) {
        assert.strictEqual(result, null);
        mode = 'bad-grant';
        return refuses(function () { return adapters.upload(pending); }, /authorization was invalid/);
    }).then(function () {
        assert.strictEqual(observations[observations.length - 1], 'authorize');
        mode = 'redirect';
        return refuses(function () { return adapters.upload(pending); }, /did not accept/);
    }).then(function () {
        assert.strictEqual(observations.filter(function (entry) { return entry === 'upload'; }).length, 1);
        mode = 'excessive';
        return refuses(adapters.poll, /exceeded its size limit/);
    }).then(function () {
        mode = 'deadline';
        return refuses(client(400).poll, /deadline expired/);
    }).then(function () { cleanup(); }, cleanup);
});
