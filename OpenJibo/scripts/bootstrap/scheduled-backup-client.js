'use strict';

var crypto = require('crypto');
var fs = require('fs');
var path = require('path');

var uploadIdPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/;
var emptyId = '00000000-0000-0000-0000-000000000000';

function validateStateRoot(root) {
    var canonical = fs.realpathSync(root);
    var info = fs.lstatSync(root);
    if (process.platform === 'win32' || canonical !== path.resolve(root) || !info.isDirectory() ||
        info.uid !== process.getuid() || (info.mode & 63) !== 0) {
        throw new Error('Scheduled backup requires an owned private POSIX state directory.');
    }
}

function validCaptureReceipt(receipt) {
    return receipt && typeof receipt.uploadId === 'string' && receipt.uploadId.length === 36 &&
        uploadIdPattern.test(receipt.uploadId) && receipt.uploadId !== emptyId &&
        Number.isSafeInteger(receipt.bytes) && receipt.bytes > 0 &&
        typeof receipt.sha256 === 'string' && receipt.sha256.length === 64 && /^[a-f0-9]+$/.test(receipt.sha256);
}

function openDetachedBackupCapture(archiveFile, receipt) {
    if (!validCaptureReceipt(receipt) || typeof archiveFile !== 'string' || !path.isAbsolute(archiveFile)) {
        throw new Error('A detached backup requires an absolute archive path and a complete capture receipt.');
    }
    validateStateRoot(path.dirname(archiveFile));
    var flags = fs.constants;
    var fd = fs.openSync(archiveFile, flags.O_RDONLY | flags.O_NOFOLLOW | flags.O_NONBLOCK);
    try {
        var info = fs.fstatSync(fd);
        if (!info.isFile() || info.nlink !== 1 || info.uid !== process.getuid() ||
            (info.mode & 63) !== 0 || info.size !== receipt.bytes) {
            throw new Error('The detached backup is not a private regular file of the declared size.');
        }
        return {
            stream: fs.createReadStream(archiveFile, { fd: fd }),
            receipt: { uploadId: receipt.uploadId, bytes: receipt.bytes, sha256: receipt.sha256 }
        };
    } catch (error) {
        fs.closeSync(fd);
        throw error;
    }
}

function writeAll(fd, buffer) {
    var offset = 0;
    while (offset < buffer.length) {
        var written = fs.writeSync(fd, buffer, offset, buffer.length - offset, null);
        if (written <= 0) throw new Error('The backup spool could not be written.');
        offset += written;
    }
}

function spoolArchive(source, fd, maximumBytes) {
    return new Promise(function (resolve, reject) {
        var digest = crypto.createHash('sha256');
        var bytes = 0;
        var finished = false;

        function fail(error) {
            if (finished) return;
            finished = true;
            source.pause();
            if (typeof source.destroy === 'function') source.destroy();
            reject(error);
        }

        source.on('error', fail);
        source.on('close', function () {
            fail(new Error('The backup capture closed before EOF.'));
        });
        source.on('end', function () {
            if (finished) return;
            if (!bytes) {
                fail(new Error('The backup capture was empty.'));
                return;
            }
            finished = true;
            resolve({ bytes: bytes, sha256: digest.digest('hex') });
        });
        source.on('data', function (chunk) {
            if (finished) return;
            try {
                if (!Buffer.isBuffer(chunk)) throw new Error('The backup capture must be a binary stream.');
                if (chunk.length > maximumBytes - bytes) throw new Error('The backup exceeded its size limit.');
                writeAll(fd, chunk);
                digest.update(chunk);
                bytes += chunk.length;
            } catch (error) {
                fail(error);
            }
        });
    });
}

function runScheduledBackupOnce(options) {
    var root = options.stateRoot;
    var limit = options.maximumBytes;
    var poll = options.poll;
    var capture = options.capture;
    var upload = options.upload;
    if (!Number.isSafeInteger(limit) || limit < 1 ||
        typeof poll !== 'function' || typeof capture !== 'function' || typeof upload !== 'function') {
        throw new TypeError('Scheduled backup requires a size limit and poll, capture, and upload adapters.');
    }
    validateStateRoot(root);
    var anonymousSpool = options.anonymousSpool === true;
    if (anonymousSpool && process.platform !== 'linux') {
        throw new Error('An anonymous backup spool requires Linux procfs.');
    }

    return Promise.resolve().then(poll).then(function (command) {
        if (command === null) return { status: 'idle' };
        var id = command && command.uploadId;
        if (typeof id !== 'string' || id.length !== 36 || !uploadIdPattern.test(id) || id === emptyId) {
            throw new Error('The scheduled backup command has an invalid upload ID.');
        }

        var attempt = path.join(root, id);
        try {
            fs.mkdirSync(attempt, 448);
        } catch (error) {
            if (error.code === 'EEXIST') return { status: 'already-attempted', uploadId: id };
            throw error;
        }

        var stateFd = fs.openSync(root, 'r');
        try { fs.fsyncSync(stateFd); }
        finally { fs.closeSync(stateFd); }

        var spool = path.join(attempt, 'archive.part');
        var fd = fs.openSync(spool, 'wx', 384);
        var archivePath = spool;
        function cleanup() {
            try { fs.closeSync(fd); }
            finally {
                if (archivePath === spool) fs.unlinkSync(spool);
            }
        }

        if (anonymousSpool) {
            var descriptorPath = '/proc/self/fd/' + fd;
            try {
                var original = fs.fstatSync(fd);
                var reopened = fs.statSync(descriptorPath);
                if (original.dev !== reopened.dev || original.ino !== reopened.ino) {
                    throw new Error('Linux procfs did not resolve the private backup spool.');
                }
                fs.unlinkSync(spool);
                archivePath = descriptorPath;
            } catch (error) {
                cleanup();
                throw error;
            }
        }

        var captureReceipt;
        return Promise.resolve().then(function () {
            return capture(id);
        }).then(function (source) {
            if (source && typeof source.on !== 'function' && source.stream) {
                captureReceipt = source.receipt;
                source = source.stream;
                if (!validCaptureReceipt(captureReceipt) ||
                    captureReceipt.uploadId !== id || captureReceipt.bytes > limit) {
                    source.destroy();
                    throw new Error('The detached capture receipt does not match this backup attempt or size limit.');
                }
            }
            return spoolArchive(source, fd, limit);
        }).then(function (archive) {
            if (captureReceipt && (captureReceipt.bytes !== archive.bytes || captureReceipt.sha256 !== archive.sha256)) {
                throw new Error('The detached archive does not match its capture receipt.');
            }
            fs.fsyncSync(fd);
            return Promise.resolve(upload({
                uploadId: id, archivePath: archivePath, bytes: archive.bytes, sha256: archive.sha256
            })).then(function (receipt) {
                if (!receipt || receipt.uploadId !== id || receipt.bytes !== archive.bytes ||
                    receipt.sha256 !== archive.sha256) {
                    throw new Error('The backup upload receipt did not match the captured archive.');
                }
                return { status: 'uploaded', uploadId: id, bytes: archive.bytes, sha256: archive.sha256 };
            });
        }).then(function (result) {
            cleanup();
            return result;
        }, function (error) {
            cleanup();
            throw error;
        });
    });
}

module.exports = {
    runScheduledBackupOnce: runScheduledBackupOnce,
    openDetachedBackupCapture: openDetachedBackupCapture
};
