'use strict';

// The waiting supervisor holds the private root's writer lock. Skill hosts
// open the same state for read-only verification while a trial is active.
var crypto = require('crypto');
var spawnSync = require('child_process').spawnSync;
var EventEmitter = require('events').EventEmitter;
var fs = require('fs');
// Stock Electron embeds Node 5.10, which exports these via constants.
var flags = require('constants');
var path = require('path');

var names = ['LICENSE', 'index.html', 'openjibo-hero.png', 'package.json', 'startup.js'];
var writerFile = '.writer.lock';
var profile = 'ssm-3.8.3-int-developer';
var limit = 4 * 1024 * 1024;
var sha = /^[a-f0-9]{64}$/;
var id = /^[a-f0-9]{32}$/;
var bootIdPattern = /^[a-f0-9]{8}(?:-[a-f0-9]{4}){3}-[a-f0-9]{12}$/;

function requireMatch(value, message) {
    if (!value) throw new Error(message || 'Stock Startup OTA request refused.');
}

function token(value, pattern, length) {
    return typeof value === 'string' && value.length === length && pattern.test(value);
}

function validTicks(value) {
    return typeof value === 'string' && value.length > 0 && value.length <= 20 && !/[^0-9]/.test(value);
}

function digest(bytes) {
    return crypto.createHash('sha256').update(bytes).digest('hex');
}

function exactKeys(object, keys) {
    return object && typeof object === 'object' && !Array.isArray(object) &&
        Object.keys(object).length === keys.length && keys.every(function (key) {
            return Object.prototype.hasOwnProperty.call(object, key);
        });
}

function privateDir(directory) {
    var info = fs.lstatSync(directory);
    requireMatch(info.isDirectory() && !info.isSymbolicLink() &&
        info.uid === process.getuid() && (info.mode & 63) === 0 &&
        fs.realpathSync(directory) === directory, 'Expected an owned private OTA directory.');
}

function lockWriter(root) {
    privateDir(root);
    requireMatch(flags.O_RDWR > 0 && flags.O_CREAT > 0 && flags.O_NOFOLLOW > 0 && flags.O_NONBLOCK > 0,
        'Stock Node cannot safely open the OTA writer lock.');
    var name = path.join(root, writerFile);
    var fd = fs.openSync(name, flags.O_RDWR | flags.O_CREAT | flags.O_NOFOLLOW | flags.O_NONBLOCK, 384);
    try {
        var info = fs.fstatSync(fd);
        requireMatch(info.isFile() && info.nlink === 1 && info.uid === process.getuid() &&
            (info.mode & 63) === 0 && info.size === 0, 'Expected an owned private OTA writer lock file.');
        // flock locks the shared open file description. The waiting process
        // keeps its copy of the descriptor until dispatch finishes or exits.
        var attempt = spawnSync('/usr/bin/flock', ['-n', '-E', '75', '3'],
            { stdio: ['ignore', 'ignore', 'ignore', fd], timeout: 5000 });
        if (attempt.error) throw attempt.error;
        requireMatch(attempt.status !== 75, 'A Startup OTA operation is already active.');
        requireMatch(attempt.status === 0, 'Could not acquire the stock Startup OTA writer lock.');
        var entry = fs.lstatSync(name);
        requireMatch(entry.isFile() && entry.nlink === 1 && entry.dev === info.dev && entry.ino === info.ino,
            'The Startup OTA writer lock changed during acquisition.');
        return fd;
    } catch (error) {
        fs.closeSync(fd);
        throw error;
    }
}

function read(file, maximum) {
    requireMatch(typeof flags.O_RDONLY === 'number' && flags.O_NOFOLLOW > 0 && flags.O_NONBLOCK > 0,
        'Stock Node cannot safely open OTA state files.');
    var fd = fs.openSync(file, flags.O_RDONLY | flags.O_NOFOLLOW | flags.O_NONBLOCK);
    try {
        var info = fs.fstatSync(fd);
        requireMatch(info.isFile() && info.nlink === 1 && info.uid === process.getuid() &&
            (info.mode & 63) === 0 && info.size > 0 && info.size <= maximum);
        var bytes = Buffer.alloc(info.size);
        var offset = 0;
        while (offset < bytes.length) {
            var count = fs.readSync(fd, bytes, offset, bytes.length - offset, offset);
            requireMatch(count > 0);
            offset += count;
        }
        requireMatch(fs.fstatSync(fd).size === info.size);
        return bytes;
    } finally { fs.closeSync(fd); }
}

function syncDir(directory) {
    var fd = fs.openSync(directory, 'r');
    try { fs.fsyncSync(fd); } finally { fs.closeSync(fd); }
}

function write(file, bytes) {
    var fd = fs.openSync(file, 'wx', 384);
    try { fs.writeFileSync(fd, bytes); fs.fsyncSync(fd); } finally { fs.closeSync(fd); }
}

function json(value) { return Buffer.from(JSON.stringify(value)); }
function randomId() { return crypto.randomBytes(16).toString('hex'); }

function checkHashes(hashes) {
    requireMatch(exactKeys(hashes, names) && names.every(function (name) {
        return token(hashes[name], sha, 64);
    }));
}

function checkFiles(files, hashes, version) {
    checkHashes(hashes);
    requireMatch(exactKeys(files, names));
    var size = 0;
    names.forEach(function (name) {
        var bytes = files[name];
        requireMatch(Buffer.isBuffer(bytes) && bytes.length > 0 && bytes.length <= limit - size);
        size += bytes.length;
        requireMatch(digest(bytes) === hashes[name]);
    });
    var manifest = JSON.parse(files['package.json'].toString('utf8'));
    requireMatch(manifest.name === 'openjibo-startup' && manifest.version === version &&
        manifest.main === 'startup.js' && exactKeys(manifest.jibo, ['main']) &&
        manifest.jibo.main === 'index.html');
}

function readFiles(directory) {
    privateDir(directory);
    requireMatch(fs.readdirSync(directory).sort().join(',') === names.join(','));
    var result = {};
    var remaining = limit;
    names.forEach(function (name) {
        result[name] = read(path.join(directory, name), remaining);
        remaining -= result[name].length;
    });
    return result;
}

function writeFiles(directory, files) {
    fs.mkdirSync(directory, 448);
    names.forEach(function (name) { write(path.join(directory, name), files[name]); });
    syncDir(directory);
}

function approval(bytes, signature, config) {
    requireMatch(Buffer.isBuffer(bytes) && bytes.length > 0 && bytes.length <= 4096 &&
        Buffer.isBuffer(signature) && signature.length >= 256 && signature.length <= 512);
    var verifier = crypto.createVerify('RSA-SHA256');
    verifier.update(bytes);
    requireMatch(verifier.verify(config.publicKey, signature), 'Stock Startup OTA signature refused.');
    var value = JSON.parse(bytes.toString('utf8'));
    requireMatch(exactKeys(value, ['schema', 'device', 'profile', 'version', 'sequence', 'expiresAtMs',
        'archiveSha256', 'baselineSha256', 'files']) && json(value).equals(bytes) &&
        value.schema === 'openjibo.stock-startup-approval.v1' && value.device === config.device &&
        value.profile === profile && value.version === '0.3.1' &&
        Number.isSafeInteger(value.sequence) && value.sequence > 0 &&
        Number.isSafeInteger(value.expiresAtMs) && value.expiresAtMs > 0 &&
        token(value.archiveSha256, sha, 64) && value.baselineSha256 === config.baselineSha256);
    checkHashes(value.files);
    return value;
}

function configuration(options) {
    requireMatch(process.platform === 'linux' && path.isAbsolute(options.root) &&
        options.root !== '/' && token(options.device, id, 32) &&
        options.profile === profile && options.converted === true && options.optedIn === true &&
        Buffer.isBuffer(options.publicKey) && options.publicKey.length <= 2048 &&
        token(options.publicKeySha256, sha, 64) && digest(options.publicKey) === options.publicKeySha256);
    checkHashes(options.baselineHashes);
    privateDir(options.root);
    var hashes = {};
    names.forEach(function (name) { hashes[name] = options.baselineHashes[name]; });
    return { root: options.root, device: options.device, publicKey: Buffer.from(options.publicKey),
        keySha256: options.publicKeySha256, baselineHashes: hashes, baselineSha256: digest(json(hashes)) };
}

function initial(config) {
    return { schema: 'openjibo.stock-startup-state.v1', device: config.device,
        keySha256: config.keySha256, baselineSha256: config.baselineSha256,
        floor: 0, phase: 'baseline', launch: null, renderer: null };
}

// Provision an empty owner-controlled directory explicitly. A missing journal
// in an initialized directory never causes the sequence floor to be reset.
function initialize(options, baselineFiles) {
    var config = configuration(options);
    var fd = lockWriter(config.root);
    try {
        requireMatch(fs.readdirSync(config.root).every(function (name) { return name === writerFile; }));
        checkFiles(baselineFiles, config.baselineHashes, '0.3.0');
        writeFiles(path.join(config.root, 'baseline'), baselineFiles);
        write(path.join(config.root, 'ota-state.json'), json(initial(config)));
        syncDir(config.root);
    } finally { fs.closeSync(fd); }
}

function open(options) {
    var config = configuration(options);
    var root = config.root;
    var statePath = path.join(root, 'ota-state.json');
    var admissionPath = path.join(root, 'ota-startup-admission.json');
    var baseline = path.join(root, 'baseline');
    var now = options.now || Date.now;
    var time = function () {
        var value = now();
        requireMatch(Number.isSafeInteger(value) && value > 0);
        return value;
    };
    function withWriter(action) {
        return Promise.resolve().then(function () {
            var fd = lockWriter(root);
            return Promise.resolve().then(action).then(function (result) {
                fs.closeSync(fd);
                return result;
            }, function (error) {
                fs.closeSync(fd);
                throw error;
            });
        });
    }
    function verifyBaseline() { checkFiles(readFiles(baseline), config.baselineHashes, '0.3.0'); }
    function readState() {
        var state = JSON.parse(read(statePath, 4096).toString('utf8'));
        requireMatch(exactKeys(state, Object.keys(initial(config))) &&
            state.schema === initial(config).schema && state.device === config.device &&
            state.keySha256 === config.keySha256 && state.baselineSha256 === config.baselineSha256 &&
            Number.isSafeInteger(state.floor) && state.floor >= 0 &&
            ['baseline', 'trial', 'confirmed', 'rollback'].indexOf(state.phase) !== -1);
        var launch = state.launch;
        requireMatch(state.phase === 'baseline' ? launch === null : state.floor > 0 &&
            exactKeys(launch, ['bootId', 'launchId', 'skillName', 'version', 'loadedDirectory']) &&
            token(launch.bootId, bootIdPattern, 36) && token(launch.launchId, id, 32) &&
            launch.skillName === 'openjibo-startup' && launch.version === '0.3.1' &&
            launch.loadedDirectory === path.join(root, launch.launchId, 'skill'));
        requireMatch(state.renderer === null || state.phase !== 'baseline' &&
            exactKeys(state.renderer, ['pid', 'startTicks']) &&
            Number.isSafeInteger(state.renderer.pid) && state.renderer.pid > 0 &&
            validTicks(state.renderer.startTicks));
        requireMatch(state.phase !== 'confirmed' || state.renderer !== null);
        return state;
    }
    function saveJson(destination, value, beforeRename) {
        var scratch = path.join(root, '.state-' + randomId());
        write(scratch, json(value));
        if (beforeRename && !beforeRename()) {
            fs.unlinkSync(scratch);
            return false;
        }
        fs.renameSync(scratch, destination);
        syncDir(root);
        return true;
    }
    function save(state, beforeRename) { return saveJson(statePath, state, beforeRename); }

    function readAdmission() {
        var record;
        try {
            record = JSON.parse(read(admissionPath, 1024).toString('utf8'));
        } catch (error) {
            if (error.code !== 'ENOENT') throw error;
            return { admittedBootId: null, maintenanceBootId: null, request: null };
        }
        if (exactKeys(record, ['admittedBootId', 'request'])) record.maintenanceBootId = null;
        requireMatch(exactKeys(record, ['admittedBootId', 'maintenanceBootId', 'request']) &&
            (record.admittedBootId === null || token(record.admittedBootId, bootIdPattern, 36)),
        'Invalid stock Startup admission record.');
        requireMatch(record.maintenanceBootId === null ||
            record.maintenanceBootId === record.admittedBootId,
        'Invalid stock Startup maintenance boot.');
        var request = record.request;
        requireMatch(request === null || exactKeys(request, ['armedBootId', 'launchId', 'sequence']) &&
            token(request.armedBootId, bootIdPattern, 36) && token(request.launchId, id, 32) &&
            Number.isSafeInteger(request.sequence) && request.sequence > 0, 'Invalid stock Startup maintenance request.');
        return record;
    }

    function inMaintenanceBoot(systemBootId) {
        requireMatch(token(systemBootId, bootIdPattern, 36));
        return readAdmission().maintenanceBootId === systemBootId;
    }

    function armMaintenance(systemBootId, launchId) {
        requireMatch(token(systemBootId, bootIdPattern, 36) && token(launchId, id, 32));
        return withWriter(function () {
            var state = readState();
            requireMatch(state.phase === 'rollback' && state.launch.launchId === launchId,
                'Expected the exact pending Startup rollback.');
            verifyBaseline();
            var admission = readAdmission();
            var request = { armedBootId: systemBootId, launchId: launchId, sequence: state.floor };
            requireMatch(!admission.request || json(admission.request).equals(json(request)),
                'A different Startup maintenance request is already armed.');
            admission.request = request;
            saveJson(admissionPath, admission);
            return { maintenanceArmed: true, launchId: launchId, sequenceFloor: state.floor, armedBootId: systemBootId };
        });
    }

    function cancelMaintenance(launchId, checkRetirement) {
        requireMatch(token(launchId, id, 32));
        return withWriter(function () {
            var admission = readAdmission();
            if (!admission.request) return { maintenanceCancelled: false };
            requireMatch(admission.request.launchId === launchId, 'The armed Startup launch does not match.');
            requireMatch(typeof checkRetirement === 'function', 'Verify Startup alias retirement before cancellation.');
            checkRetirement();
            admission.request = null;
            saveJson(admissionPath, admission);
            return { maintenanceCancelled: true, launchId: launchId };
        });
    }

    // The boot entry must call this before it makes native skill admission
    // possible, including ordinary starts. The OTA lock serializes competing
    // boot entries, and admittedBootId prevents cleanup after release.
    function beforeStartupAdmission(systemBootId, retireAlias, checkRetirement) {
        requireMatch(token(systemBootId, bootIdPattern, 36) && typeof retireAlias === 'function');
        return withWriter(function () {
            var admission = readAdmission();
            var receipt = { maintenanceApplied: false, bootId: systemBootId };
            if (admission.maintenanceBootId !== systemBootId) admission.maintenanceBootId = null;
            if (admission.request) {
                var request = admission.request;
                var state = readState();
                if (state.floor > request.sequence || state.phase === 'baseline' && state.floor === request.sequence) {
                    verifyBaseline();
                    admission.request = null;
                    return releaseAdmission();
                }
                requireMatch(admission.admittedBootId !== systemBootId && request.armedBootId !== systemBootId,
                    'Startup maintenance requires a new boot before launch admission.');
                requireMatch(state.phase === 'rollback' && state.launch.bootId !== systemBootId &&
                    state.launch.launchId === request.launchId && state.floor === request.sequence,
                    'The pending Startup launch no longer matches the maintenance request.');
                verifyBaseline();
                return Promise.resolve(retireAlias(state.launch.loadedDirectory)).then(function (removed) {
                    requireMatch(typeof removed === 'boolean', 'Expected a verified Startup alias result.');
                    admission.request = null;
                    admission.maintenanceBootId = systemBootId;
                    receipt = { maintenanceApplied: true, aliasRemoved: removed, bootId: systemBootId,
                        launchId: request.launchId, sequenceFloor: state.floor };
                    return releaseAdmission();
                });
            }
            return releaseAdmission();

            function releaseAdmission() {
                if (checkRetirement) checkRetirement();
                admission.admittedBootId = systemBootId;
                saveJson(admissionPath, admission);
                return receipt;
            }
        });
    }
    function matches(expected, receipt) {
        return receipt && receipt.bootId === expected.bootId && receipt.launchId === expected.launchId;
    }
    function verifyRelease(state) {
        var directory = path.dirname(state.launch.loadedDirectory);
        privateDir(directory);
        var offer = approval(read(path.join(directory, 'approval.json'), 4096),
            read(path.join(directory, 'approval.sig'), 512), config);
        requireMatch(offer.sequence === state.floor);
        checkFiles(readFiles(state.launch.loadedDirectory), offer.files, offer.version);
        return offer;
    }
    function restore(state) {
        verifyBaseline();
        state.phase = 'rollback';
        save(state);
        return rollbackState(state);
    }
    function rollbackState(state) {
        return { state: 'rollback-pending', directory: baseline,
            invalidatedLaunch: state.launch, renderer: state.renderer };
    }
    function selection() {
        var state = readState();
        if (state.phase === 'trial') return restore(state);
        if (state.phase === 'rollback') {
            verifyBaseline();
            return rollbackState(state);
        }
        if (state.phase === 'confirmed') {
            try { verifyRelease(state); }
            catch (_) { return restore(state); }
            return { state: 'confirmed', directory: state.launch.loadedDirectory };
        }
        verifyBaseline();
        return { state: 'baseline', directory: baseline };
    }
    // The skill host may verify a launch, but only the supervisor changes state.
    function verifySkillLaunch(directory, systemBootId) {
        var state = readState();
        if (directory === baseline) {
            requireMatch(state.phase === 'baseline' || state.phase === 'rollback', 'Baseline Startup is not selected.');
            verifyBaseline();
        } else {
            requireMatch(state.launch && state.launch.loadedDirectory === directory &&
                (state.phase === 'confirmed' || state.phase === 'trial' && state.launch.bootId === systemBootId),
                'Managed Startup is not selected for this boot.');
            var offer = verifyRelease(state);
            if (state.phase === 'trial') requireMatch(offer.expiresAtMs > time(), 'Startup trial approval expired.');
        }
        var current = readState();
        requireMatch(current.phase === state.phase && current.floor === state.floor &&
            (!state.launch || matches(state.launch, current.launch)), 'Startup selection changed during verification.');
        return state.phase;
    }
    function begin(packet, systemBootId) {
        requireMatch(!inMaintenanceBoot(systemBootId), 'Exit fenced maintenance before starting a new Startup trial.');
        var state = readState();
        requireMatch(state.phase === 'baseline', 'Restore and verify the baseline before a new Startup trial.');
        verifyBaseline();
        requireMatch(token(systemBootId, bootIdPattern, 36));
        var offer = approval(packet.metadata, packet.signature, config);
        requireMatch(offer.sequence > state.floor && offer.expiresAtMs > time(), 'Startup approval expired or was already used.');
        checkFiles(packet.files, offer.files, offer.version);
        var launchId = randomId();
        var directory = path.join(root, launchId);
        var skill = path.join(directory, 'skill');
        fs.mkdirSync(directory, 448);
        writeFiles(skill, packet.files);
        write(path.join(directory, 'approval.json'), packet.metadata);
        write(path.join(directory, 'approval.sig'), packet.signature);
        syncDir(directory);
        state.floor = offer.sequence;
        state.phase = 'trial';
        state.renderer = null;
        state.launch = { bootId: systemBootId, launchId: launchId, skillName: 'openjibo-startup',
            version: offer.version, loadedDirectory: skill };
        verifyRelease(state);
        save(state);
        return Object.freeze(state.launch);
    }
    function pinRenderer(launch, renderer) {
        var state = readState();
        requireMatch(state.phase === 'trial' && matches(state.launch, launch) && state.renderer === null &&
            matches(state.launch, renderer) && renderer.systemBootId === state.launch.bootId &&
            Number.isSafeInteger(renderer.pid) && renderer.pid > 0 &&
            validTicks(renderer.startTicks));
        state.renderer = { pid: renderer.pid, startTicks: renderer.startTicks };
        save(state);
    }
    function checkDisplay(launch, skill, waiting) {
        var state = readState();
        requireMatch(state.phase === 'trial' && state.renderer && matches(state.launch, launch) &&
            matches(state.launch, skill) && matches(state.launch, waiting) &&
            skill.skillName === state.launch.skillName && skill.version === state.launch.version &&
            skill.loadedDirectory === state.launch.loadedDirectory && skill.initDone === true &&
            skill.rendererVisible === true && waiting.waitingScreenHidden === true &&
            typeof skill.isCurrent === 'function' && typeof waiting.isCurrent === 'function');
        return Promise.all([skill.isCurrent(), waiting.isCurrent()]).then(function (current) {
            requireMatch(current[0] === true && current[1] === true);
        });
    }
    function confirm(launch) {
        var state = readState();
        requireMatch(state.phase === 'trial' && state.renderer && matches(state.launch, launch));
        requireMatch(verifyRelease(state).expiresAtMs > time());
        state.phase = 'confirmed';
        save(state);
        return { state: 'confirmed', directory: state.launch.loadedDirectory };
    }
    function checkRollback(launch, systemBootId, reports) {
        var exit = reports.exit;
        var waiting = reports.waiting;
        var state = readState();
        requireMatch(state.phase === 'rollback' && matches(state.launch, launch) &&
            matches(state.launch, exit) && matches(state.launch, waiting) &&
            exit.systemBootId === systemBootId && waiting.systemBootId === systemBootId &&
            waiting.waitingScreenVisible === true && typeof waiting.isCurrent === 'function' &&
            typeof waiting.isCurrentNow === 'function' &&
            typeof reports.verifyRegistration === 'function');
        var previousBootEnded = state.launch.bootId !== systemBootId;
        requireMatch(state.renderer ? exit.exitObserved === true &&
            exit.pid === state.renderer.pid && exit.startTicks === state.renderer.startTicks :
            previousBootEnded && exit.previousBootEnded === true);
        verifyBaseline();
        return Promise.resolve(waiting.isCurrent()).then(function (current) {
            requireMatch(current === true);
            return Promise.resolve(reports.verifyRegistration()).then(function (checkAlias) {
                requireMatch(typeof checkAlias === 'function');
                return Promise.resolve(waiting.isCurrent()).then(function (stillCurrent) {
                    requireMatch(stillCurrent === true);
                    return checkAlias;
                });
            });
        }).then(function (checkAlias) {
            var evidence = {
                sequence: state.floor,
                launchId: launch.launchId,
                launchBootId: launch.bootId,
                recoveryBootId: systemBootId,
                rendererExitVerified: !!state.renderer,
                rendererExitVerifiedBeforeCleanupTerminate: launch.bootId === systemBootId &&
                    reports.rendererExitVerifiedBeforeCleanupTerminate === true,
                waitingScreenRecheckedAfterExitProof: true
            };
            if (!state.renderer) evidence.previousBootEnded = true;
            return { checkAlias: checkAlias, checkWaitingNow: waiting.isCurrentNow, evidence: evidence };
        });
    }
    function finishRollback(launch, proof, beforeDeadline) {
        var state = readState();
        requireMatch(state.phase === 'rollback' && matches(state.launch, launch) &&
            proof && proof.evidence.sequence === state.floor);
        verifyBaseline();
        var pending = rollbackState(state);
        state.phase = 'baseline';
        state.launch = null;
        state.renderer = null;
        // The waiting owner lives in this process. Check its observation after
        // the potentially slow fence checks and immediately before the rename.
        if (!save(state, function () {
            try {
                proof.checkAlias();
                return proof.checkWaitingNow() === true && beforeDeadline();
            } catch (_) { return false; }
        })) return pending;
        return { state: 'baseline-restored', directory: baseline, rollbackEvidence: proof.evidence };
    }
    function recover(systemBootId, adapter, timeoutMs, rollbackConfirmedLaunch) {
        requireMatch(typeof adapter === 'function' && Number.isSafeInteger(timeoutMs) &&
            timeoutMs > 0 && timeoutMs <= 30000 && token(systemBootId, bootIdPattern, 36));
        var state = readState();
        var pending = rollbackConfirmedLaunch && state.phase === 'confirmed' ? restore(state) : selection();
        if (pending.state !== 'rollback-pending') return Promise.resolve(pending);
        var cancellation = cancellationScope();
        var began = process.hrtime();
        return bounded(function () {
            return Promise.resolve(adapter(pending, cancellation, systemBootId)).then(function (reports) {
                if (!cancellation.cancelled) {
                    return checkRollback(pending.invalidatedLaunch, systemBootId, reports);
                }
            });
        }, cancellation, timeoutMs, began).then(function (proof) {
            try { return finishRollback(pending.invalidatedLaunch, proof, function () {
                return elapsedMilliseconds(began) < timeoutMs;
            }); }
            finally { cancellation.cancel(); }
        }, function () { return pending; });
    }
    function runTrial(packet, systemBootId, adapters, timeoutMs) {
        requireMatch(adapters && typeof adapters.activate === 'function' &&
            typeof adapters.restore === 'function' && Number.isSafeInteger(timeoutMs) &&
            timeoutMs > 0 && timeoutMs <= 30000);
        var launch = begin(packet, systemBootId);
        var cancellation = cancellationScope();
        return bounded(function () {
            return Promise.resolve(adapters.activate(launch, function (identity) {
                requireMatch(!cancellation.cancelled);
                pinRenderer(launch, identity);
            }, cancellation)).then(function (reports) {
                if (!cancellation.cancelled) return checkDisplay(launch, reports.skill, reports.waiting);
            });
        }, cancellation, timeoutMs).then(function () {
            try { return confirm(launch); }
            finally { cancellation.cancel(); }
        }).then(null, function (error) {
            if (readState().phase === 'confirmed') throw error;
            return recover(systemBootId, adapters.restore, timeoutMs);
        });
    }
    // No new boot may reuse an interrupted launch. The caller must reconcile
    // renderer exit and the original waiting screen before clearing rollback.
    verifyBaseline();
    return { withWriter: withWriter, begin: begin, pinRenderer: pinRenderer, selection: selection, verifySkillLaunch: verifySkillLaunch,
        recover: recover, runTrial: runTrial, armMaintenance: armMaintenance,
        cancelMaintenance: cancelMaintenance, beforeStartupAdmission: beforeStartupAdmission,
        inMaintenanceBoot: inMaintenanceBoot };
}

function cancellationScope() {
    var events = new EventEmitter();
    var scope = { cancelled: false };
    scope.signal = {
        get aborted() { return scope.cancelled; },
        addEventListener: function (event, listener) { events.on(event, listener); },
        removeEventListener: function (event, listener) { events.removeListener(event, listener); }
    };
    scope.cancel = function () {
        if (scope.cancelled) return;
        scope.cancelled = true;
        events.emit('abort');
    };
    return scope;
}

function elapsedMilliseconds(began) {
    var span = process.hrtime(began);
    return span[0] * 1000 + span[1] / 1000000;
}

function bounded(action, cancellation, timeoutMs, began) {
    var timer;
    began = began || process.hrtime();
    var timeout = new Promise(function (_, reject) {
        timer = setTimeout(function () {
            cancellation.cancel();
            reject(new Error('Stock Startup OTA observation timed out.'));
        }, timeoutMs);
    });
    return Promise.race([Promise.resolve().then(action), timeout]).then(function (value) {
        clearTimeout(timer);
        if (elapsedMilliseconds(began) >= timeoutMs) cancellation.cancel();
        requireMatch(!cancellation.cancelled);
        return value;
    }, function (error) {
        clearTimeout(timer);
        cancellation.cancel();
        throw error;
    });
}

module.exports = { initialize: initialize, open: open, fileNames: Object.freeze(names.slice()) };
