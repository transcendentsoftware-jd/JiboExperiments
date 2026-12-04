'use strict';

var assert = require('assert');
var crypto = require('crypto');
var fork = require('child_process').fork;
var fs = require('fs');
var os = require('os');
var path = require('path');
var stream = require('stream');
var backup = require('./scheduled-backup-client');
var run = backup.runScheduledBackupOnce;

var id = '1767daa7-057a-4688-8fe6-816ac0645eb0';
var next = '9e5a3ea5-1b6f-473c-8e58-35927db4d6d1';
var first = Buffer.from([0, 12, 45]);
var second = Buffer.from([90, 253]);
var expected = Buffer.concat([first, second]);
var digest = crypto.createHash('sha256').update(expected).digest('hex');
if (process.argv[2] === '--crash-worker') {
    runCrashWorker(process.argv[3]);
    return;
}
var temp = fs.realpathSync(os.tmpdir());
var root = fs.mkdtempSync(path.join(temp, 'openjibo-backup-fixture-'));
var casesPassed = 0;

function capture() {
    var parts = [first, second, null];
    return new stream.Readable({ read: function () { this.push(parts.shift()); } });
}

function options(name, extra) {
    var stateRoot = path.join(root, name);
    fs.mkdirSync(stateRoot, 448);
    return Object.assign({
        stateRoot: stateRoot,
        maximumBytes: expected.length,
        poll: function () { return { uploadId: id }; },
        capture: capture,
        upload: function (candidate) {
            assert.strictEqual(candidate.bytes, expected.length);
            assert.strictEqual(candidate.sha256, digest);
            assert.strictEqual(fs.statSync(candidate.archivePath).mode & 511, 384);
            assert.ok(fs.readFileSync(candidate.archivePath).equals(expected));
            return { uploadId: candidate.uploadId, bytes: candidate.bytes, sha256: candidate.sha256 };
        }
    }, extra);
}

function unexpected() { throw new Error('Unexpected adapter call.'); }
function rejects(action, pattern) {
    return Promise.resolve().then(action).then(function () {
        throw new Error('Expected the backup attempt to fail.');
    }, function (error) { assert.ok(pattern.test(error.message), error.message); });
}
function check(test) {
    return Promise.resolve().then(test).then(function () { casesPassed++; });
}

function idle() {
    return run(options('idle', {
        poll: function () { return null; }, capture: unexpected, upload: unexpected
    })).then(function (result) { assert.deepStrictEqual(result, { status: 'idle' }); });
}

function completedAndRepeated() {
    var fixture = options('success');
    return run(fixture).then(function (result) {
        assert.deepStrictEqual(result, { status: 'uploaded', uploadId: id, bytes: expected.length, sha256: digest });
        assert.deepStrictEqual(fs.readdirSync(path.join(fixture.stateRoot, id)), []);
        return run(Object.assign({}, fixture, { capture: unexpected, upload: unexpected }));
    }).then(function (result) {
        assert.deepStrictEqual(result, { status: 'already-attempted', uploadId: id });
    });
}

function concurrentPolls() {
    var fixture = options('concurrent');
    var calls = 0;
    var original = fixture.upload;
    fixture.upload = function (archive) { calls++; return original(archive); };
    return Promise.all([run(fixture), run(fixture)]).then(function (results) {
        assert.deepStrictEqual(results.map(function (r) { return r.status; }).sort(), ['already-attempted', 'uploaded']);
        assert.strictEqual(calls, 1);
    });
}

function oversize() {
    var fixture = options('oversize', { maximumBytes: expected.length - 1, upload: unexpected });
    return rejects(function () { return run(fixture); }, /exceeded its size limit/).then(function () {
        assert.deepStrictEqual(fs.readdirSync(path.join(fixture.stateRoot, id)), []);
    });
}

function malformedId() {
    var fixture = options('malformed', { capture: unexpected, upload: unexpected });
    return Promise.all(['../escape', id + '\n', '00000000-0000-0000-0000-000000000000'].map(function (bad) {
        var request = Object.assign({}, fixture, { poll: function () { return { uploadId: bad }; } });
        return rejects(function () { return run(request); }, /invalid upload ID/);
    })).then(function () { assert.deepStrictEqual(fs.readdirSync(fixture.stateRoot), []); });
}

function ambiguousReceipt() {
    var fixture = options('ambiguous', { upload: function () { return null; } });
    var original = options('replacement').upload;
    return rejects(function () { return run(fixture); }, /receipt did not match/).then(function () {
        assert.deepStrictEqual(fs.readdirSync(path.join(fixture.stateRoot, id)), []);
        return run(Object.assign({}, fixture, { capture: unexpected, upload: unexpected }));
    }).then(function (result) {
        assert.deepStrictEqual(result, { status: 'already-attempted', uploadId: id });
        return run(Object.assign({}, fixture, { poll: function () { return { uploadId: next }; }, upload: original }));
    }).then(function (result) { assert.strictEqual(result.uploadId, next); });
}

function emptyCapture() {
    var fixture = options('empty', {
        capture: function () { return new stream.Readable({ read: function () { this.push(null); } }); },
        upload: unexpected
    });
    return rejects(function () { return run(fixture); }, /capture was empty/);
}

function detachedCapture() {
    var directory = path.join(root, 'producer');
    fs.mkdirSync(directory, 448);
    var archive = path.join(directory, 'archive.bin');
    var linked = path.join(directory, 'link.bin');
    fs.writeFileSync(archive, expected, { mode: 384 });
    fs.symlinkSync(archive, linked);
    var receipt = { uploadId: id, bytes: expected.length, sha256: digest };
    assert.throws(function () { backup.openDetachedBackupCapture(linked, receipt); }, /ELOOP/);
    fs.unlinkSync(linked);
    fs.linkSync(archive, linked);
    assert.throws(function () { backup.openDetachedBackupCapture(archive, receipt); }, /private regular file/);
    fs.unlinkSync(linked);

    function completedCapture(overrides) {
        return backup.openDetachedBackupCapture(archive, Object.assign({}, receipt, overrides));
    }
    assert.throws(function () { completedCapture({ bytes: expected.length - 1 }); }, /declared size/);
    fs.chmodSync(archive, 420);
    assert.throws(function () { completedCapture(); }, /private regular file/);
    fs.chmodSync(archive, 384);
    var valid = options('detached-valid', { capture: function () { return completedCapture(); } });
    var wrongId = options('detached-other-attempt', {
        capture: function () { return completedCapture({ uploadId: next }); }, upload: unexpected
    });
    var changed = options('detached-changed', {
        capture: function () {
            var opened = completedCapture();
            fs.writeFileSync(archive, Buffer.alloc(expected.length, 9));
            return opened;
        },
        upload: unexpected
    });
    return run(valid).then(function (result) {
        assert.strictEqual(result.status, 'uploaded');
        return rejects(function () { return run(wrongId); }, /does not match this backup attempt/);
    }).then(function () {
        return rejects(function () { return run(changed); }, /does not match its capture receipt/);
    }).then(function () {
        assert.ok(fs.existsSync(archive));
        fs.unlinkSync(archive);
        fs.rmdirSync(directory);
    });
}

function publishDetachedCapture() {
    var input = path.join(root, 'publication-input');
    var ready = path.join(root, 'publication-ready');
    fs.mkdirSync(input, 448);
    fs.mkdirSync(ready, 448);
    var archiveFile = path.join(input, 'completed.bin');
    fs.writeFileSync(archiveFile, expected, { mode: 384 });
    var request = { archiveFile: archiveFile, readyRoot: ready, uploadId: id, maximumBytes: expected.length };
    var readyPath = path.join(ready, id + '.archive');
    return rejects(function () {
        return backup.publishDetachedBackupArchive(Object.assign({}, request, { maximumBytes: expected.length - 1 }));
    }, /private regular file/).then(function () {
        assert.deepStrictEqual(fs.readdirSync(ready), []);
        return backup.publishDetachedBackupArchive(request);
    }).then(function (published) {
        assert.strictEqual(published.archivePath, readyPath);
        assert.deepStrictEqual(published.receipt, { uploadId: id, bytes: expected.length, sha256: digest });
        assert.strictEqual(fs.statSync(readyPath).mode & 511, 384);
        assert.strictEqual(fs.statSync(readyPath).nlink, 1);
        assert.deepStrictEqual(fs.readdirSync(ready), [id + '.archive']);
        var fixture = options('published-capture', { capture: function () {
            return backup.openDetachedBackupCapture(published.archivePath, published.receipt);
        } });
        return run(fixture);
    }).then(function (result) {
        assert.strictEqual(result.status, 'uploaded');
        fs.writeFileSync(archiveFile, Buffer.alloc(expected.length, 3));
        return rejects(function () { return backup.publishDetachedBackupArchive(request); }, /EEXIST/);
    }).then(function () {
        assert.deepStrictEqual(fs.readdirSync(ready), [id + '.archive']);
        assert.ok(fs.readFileSync(readyPath).equals(expected));
        assert.ok(fs.readFileSync(archiveFile).equals(Buffer.alloc(expected.length, 3)));
        fs.unlinkSync(readyPath);
        fs.unlinkSync(archiveFile);
        fs.rmdirSync(ready);
        fs.rmdirSync(input);
    });
}

function runCrashWorker(stateRoot) {
    run({
        stateRoot: stateRoot,
        anonymousSpool: true,
        maximumBytes: expected.length,
        poll: function () { return { uploadId: id }; },
        capture: capture,
        upload: function (candidate) {
            assert.strictEqual(candidate.sha256, digest);
            assert.strictEqual(fs.statSync(candidate.archivePath).nlink, 0);
            assert.ok(fs.readFileSync(candidate.archivePath).equals(expected));
            // A pending promise alone does not keep a Node subprocess alive.
            var hold = setInterval(function () {}, 1000);
            process.once('disconnect', function () { clearInterval(hold); });
            process.send('ready');
            return new Promise(function () {});
        }
    }).catch(function (error) {
        console.error(error);
        process.exit(1);
    });
}

function processExitDuringUpload() {
    var fixture = options('forced-exit', { anonymousSpool: true });
    var attempt = path.join(fixture.stateRoot, id);
    return new Promise(function (resolve, reject) {
        var child = fork(__filename, ['--crash-worker', fixture.stateRoot]);
        var ready = false;
        var timer = setTimeout(function () { child.kill('SIGKILL'); }, 5000);
        child.once('error', function (error) { clearTimeout(timer); reject(error); });
        child.once('message', function (message) {
            ready = message === 'ready';
            child.kill('SIGKILL');
        });
        child.once('exit', function (code, signal) {
            clearTimeout(timer);
            if (!ready || signal !== 'SIGKILL') {
                reject(new Error('The crash fixture did not exit during upload.'));
                return;
            }
            resolve();
        });
    }).then(function () {
        assert.deepStrictEqual(fs.readdirSync(attempt), []);
        return run(Object.assign({}, fixture, { capture: unexpected, upload: unexpected }));
    }).then(function (result) {
        assert.deepStrictEqual(result, { status: 'already-attempted', uploadId: id });
        fixture.poll = function () { return { uploadId: next }; };
        return run(fixture);
    }).then(function (result) {
        assert.strictEqual(result.uploadId, next);
        assert.deepStrictEqual(fs.readdirSync(path.join(fixture.stateRoot, next)), []);
    });
}

function cleanup() {
    assert.strictEqual(path.dirname(root), temp);
    assert.ok(/^openjibo-backup-fixture-/.test(path.basename(root)));
    fs.readdirSync(root).forEach(function (test) {
        var directory = path.join(root, test);
        fs.readdirSync(directory).forEach(function (attempt) {
            var child = path.join(directory, attempt);
            assert.deepStrictEqual(fs.readdirSync(child), []);
            fs.rmdirSync(child);
        });
        fs.rmdirSync(directory);
    });
    fs.rmdirSync(root);
}

var cases = [idle, completedAndRepeated, concurrentPolls, oversize, malformedId, ambiguousReceipt, emptyCapture, detachedCapture, publishDetachedCapture];
if (process.platform === 'linux') cases.push(processExitDuringUpload);

cases.reduce(function (done, test) { return done.then(function () { return check(test); }); }, Promise.resolve())
    .then(function () {
        cleanup();
        console.log(JSON.stringify({ casesPassed: casesPassed, robotContacted: false, storageContacted: false }));
    }, function (error) {
        console.error(error);
        process.exitCode = 1;
    });
