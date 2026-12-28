'use strict';

// Runs inside the selected Node runtime. The detached host creates the fixture.
var assert = require('assert');
var spawn = require('child_process').spawn;
var crypto = require('crypto');
var EventEmitter = require('events').EventEmitter;
var fs = require('fs');
var http = require('http');
var path = require('path');
var vm = require('vm');
var ota = require('../../robot/startup-launcher/stock-startup-ota.js');
var stock = require('../../robot/startup-launcher/stock-startup-process.js');
var waitingHook = require('../../robot/startup-launcher/stock-startup-waiting-hook.js');
var waitingRecovery = require('../../robot/startup-launcher/stock-startup-waiting-recovery.js');
var registration = require('../../robot/startup-launcher/stock-startup-registration.js');
var fence = require('../../robot/startup-launcher/stock-startup-registry-fence.js');
var skillHook = require('../../robot/startup-launcher/stock-startup-skill-hook.js');
var skillLaunch = require('../../robot/startup-launcher/stock-startup-skill-launch.js');

var args = process.argv.slice(2);
var runtimeVersions = { 'stock-armv7': 'v5.10.0', 'stock-armv7-node-6': 'v6.9.2' };
var pinnedVersion = Object.prototype.hasOwnProperty.call(runtimeVersions, args[0]) && runtimeVersions[args[0]];
assert(args.length === 3 && (pinnedVersion || args[0] === 'host-fixture'));
assert.strictEqual(process.platform, 'linux');
if (pinnedVersion) {
    assert.strictEqual(process.arch, 'arm');
    assert.strictEqual(process.version, pinnedVersion, 'Expected the pinned stock ARM runtime.');
}

var fixture = JSON.parse(fs.readFileSync(args[1], 'utf8'), function (_, value) {
    return value && value.type === 'Buffer' ? Buffer.from(value.data) : value;
});
var scratch = fs.realpathSync(args[2]);
var packageConfig = {
    device: '123456789012345678901234567890ab',
    profile: 'ssm-3.8.3-int-developer',
    converted: true,
    optedIn: true,
    publicKey: fixture.publicKey,
    publicKeySha256: crypto.createHash('sha256').update(fixture.publicKey).digest('hex'),
    baselineHashes: fixture.baselineHashes,
    now: function () { return 1800000000000; }
};
var boot = '11111111-1111-4111-8111-111111111111';
var restartedBoot = '22222222-2222-4222-8222-222222222222';
function state(name) {
    var options = Object.assign({}, packageConfig, { root: path.join(scratch, name) });
    fs.mkdirSync(options.root, 448);
    ota.initialize(options, fixture.baselineFiles);
    return options;
}
function identity(launch) {
    return Object.assign({}, launch, { systemBootId: launch.bootId, pid: 123, startTicks: '429' });
}
function current() { return true; }
function restored(pending, cancellation, systemBootId) {
    var launch = pending.invalidatedLaunch;
    return {
        exit: Object.assign({}, launch, pending.renderer, { systemBootId: systemBootId, exitObserved: true }),
        waiting: Object.assign({}, launch, { systemBootId: systemBootId,
            waitingScreenVisible: true, isCurrent: current, isCurrentNow: current }),
        verifyRegistration: function () { return function () {}; }
    };
}

function checkConfirmation() {
    var options = state('confirm');
    return ota.open(options).runTrial(fixture.packets[0], boot, {
        activate: function (launch, pin) {
            pin(identity(launch));
            return {
                skill: Object.assign({}, launch, { initDone: true, rendererVisible: true, isCurrent: current }),
                waiting: Object.assign({}, launch, { waitingScreenHidden: true, isCurrent: current })
            };
        },
        restore: function () { assert.fail('Healthy trial requested rollback'); }
    }, 3000).then(function (result) {
        assert.strictEqual(result.state, 'confirmed');
        assert.deepStrictEqual(ota.open(options).selection(), result);
    });
}

function checkTimeout() {
    var options = state('timeout');
    var service = ota.open(options);
    var cancellation;
    return service.runTrial(fixture.packets[0], boot, {
        activate: function (launch, pin, signal) {
            pin(identity(launch));
            cancellation = signal;
            return new Promise(function () {});
        },
        restore: restored
    }, 1000).then(function (result) {
        assert.strictEqual(cancellation.cancelled, true);
        assert.strictEqual(result.state, 'baseline-restored');
        assert.throws(function () { ota.open(options).begin(fixture.packets[0], boot); }, /already used/);
    });
}

function checkRestart() {
    var options = state('interrupted');
    var service = ota.open(options);
    var packet = fixture.packets[0];
    assert.throws(function () {
        service.begin(Object.assign({}, packet, { signature: Buffer.alloc(256) }), boot);
    }, /signature/);
    var launch = service.begin(packet, boot);
    service.pinRenderer(launch, identity(launch));
    var reopened = ota.open(options);
    assert.strictEqual(reopened.selection().state, 'rollback-pending');
    return reopened.recover(restartedBoot, restored, 3000).then(function (result) {
        assert.strictEqual(result.state, 'baseline-restored');
        assert.strictEqual(reopened.selection().state, 'baseline');
    });
}

function checkLegacyFileFlags() {
    var options = state('legacy-flags');
    var legacyFs = Object.create(fs);
    Object.defineProperty(legacyFs, 'constants', { value: undefined });
    var source = fs.readFileSync(require.resolve('../../robot/startup-launcher/stock-startup-ota.js'), 'utf8');
    var loaded = { exports: {} };
    vm.runInThisContext('(function (require, module) {\n' + source + '\n})')(function (name) {
        return name === 'fs' ? legacyFs : require(name);
    }, loaded);
    assert.strictEqual(loaded.exports.open(options).selection().state, 'baseline');
    var journal = path.join(options.root, 'ota-state.json');
    fs.renameSync(journal, journal + '.original');
    fs.symlinkSync(journal + '.original', journal);
    assert.throws(function () { loaded.exports.open(options).selection(); }, /ELOOP/);
}

function checkStockTransport() {
    var options = state('transport');
    var developerRoot = path.join(scratch, 'dev');
    fs.mkdirSync(developerRoot, 448);
    var alias = registration.location(developerRoot);
    var expectedWaitingUrl = 'file:///fixture/waiting/index.html';
    var waiting = Object.assign(new EventEmitter(), {
        visible: true, isVisible: function () { return this.visible; },
        webContents: Object.assign(new EventEmitter(), {
            getURL: function () { return expectedWaitingUrl; },
            isCrashed: function () { return false; }, isLoadingMainFrame: function () { return false; }
        })
    });
    waitingHook.registerWaitingWindow(function () { return waiting; }, expectedWaitingUrl);

    var records = [];
    var requests = [];
    var index;
    var server = http.createServer(function (req, res) {
        var route = req.method + ' ' + req.url;
        requests.push(route);
        if (route === 'GET /skill/list') { res.end(JSON.stringify({ skills: records })); return; }
        if (route === 'POST /skill/refresh') {
            var manifest = JSON.parse(fs.readFileSync(path.join(alias, 'package.json'), 'utf8'));
            records = [{ name: manifest.name, version: manifest.version, path: alias, running: false }];
            res.writeHead(204); res.end(); return;
        }
        if (route !== 'POST /launch-dev') { res.writeHead(500); res.end(); return; }
        var body = '';
        req.setEncoding('utf8');
        req.on('data', function (text) { body += text; });
        req.on('end', function () {
            Promise.resolve().then(function () {
                assert.strictEqual(req.headers['content-type'], 'text/plain');
                assert.strictEqual(body, '{"command":"openjibo-startup"}');
                index = registration.resolveIndex(options, developerRoot, path.join(alias, 'index.html'));
                var descriptor = skillLaunch.forSkillHost(options, index, 8000);
                var url = 'about:blank';
                var ipc = new EventEmitter();
                var contents = Object.assign(new EventEmitter(), {
                    getURL: function () { return url; },
                    isCrashed: function () { return false; }, isLoadingMainFrame: function () { return false; },
                    send: function (event, channel, expectedUrl) {
                        assert.strictEqual(event, 'openjibo-startup-renderer-identity');
                        assert.strictEqual(expectedUrl, url);
                        setImmediate(function () { ipc.emit(channel, { sender: contents }, process.pid); });
                    }
                });
                var window = { webContents: contents, isVisible: function () { return url !== 'about:blank'; } };
                return skillHook.armPausedStartup(descriptor, {
                    ipcMain: ipc, getSkillWindow: function () { return window; },
                    navigate: function () {
                        contents.emit('did-start-loading');
                        url = 'file://' + index;
                        contents.emit('did-navigate', {}, url);
                        waiting.visible = false;
                        waiting.emit('hide');
                        ipc.emit('init-done', { sender: contents });
                    },
                    abandon: function () { assert.fail('Approved renderer was abandoned.'); }
                });
            }).then(function () { res.end('{"Status":"OK"}'); }, function (error) {
                res.writeHead(500); res.end();
                console.error(error.stack);
                process.exitCode = 1;
            });
        });
    });
    return new Promise(function (resolve, reject) {
        server.once('error', reject);
        server.listen(0, '127.0.0.1', function () {
            var port = server.address().port;
            resolve(waitingRecovery.open({ ota: options, developerSkillRoot: developerRoot,
                socketDirectory: scratch, timeoutMs: 8000, skillsServicePort: port, systemManagerPort: port
            }).run(fixture.packets[0]));
        });
    }).then(function (result) {
        server.close();
        assert.strictEqual(result.state, 'confirmed');
        assert.strictEqual(waiting.visible, false);
        assert.strictEqual(skillLaunch.forSkillHost(options, index, 8000), null);
        assert.deepStrictEqual(requests, ['GET /skill/list', 'POST /skill/refresh', 'GET /skill/list', 'POST /launch-dev']);
    }, function (error) {
        server.close();
        throw error;
    });
}

function checkStoppedRendererRecovery() {
    var options = state('stopped-recovery');
    var developerRoot = path.join(scratch, 'stopped-dev');
    fs.mkdirSync(developerRoot, 448);
    var service = ota.open(options);
    var systemBoot = stock.currentBootId();
    var launch = service.begin(fixture.packets[0], systemBoot);
    var alias = registration.publish(options, developerRoot, launch.loadedDirectory);
    var visible = true;
    var listed = true;
    var requests = [];
    var url = 'file:///fixture/waiting/index.html';
    var waiting = Object.assign(new EventEmitter(), {
        isVisible: function () { return visible; },
        webContents: Object.assign(new EventEmitter(), {
            getURL: function () { return url; },
            isCrashed: function () { return false; },
            isLoadingMainFrame: function () { return false; }
        })
    });
    waitingHook.registerWaitingWindow(function () { return waiting; }, url);
    var server = http.createServer(function (req, res) {
        var route = req.method + ' ' + req.url;
        requests.push(route);
        if (route === 'GET /skill/list') {
            res.end(JSON.stringify({ skills: listed ?
                [{ name: 'openjibo-startup', version: '0.3.1', path: alias, running: false }] : [] }));
        } else {
            res.writeHead(404);
            res.end();
        }
    });
    // The HTTP fixture models native admission. The real fence is exercised
    // separately against a stock manager and a Linux mount namespace.
    var hold = fence.hold;
    fence.hold = function () { return function () {}; };
    var child = spawn('/bin/sleep', ['20'], { stdio: 'ignore' });
    return new Promise(function (resolve, reject) {
        child.once('error', reject);
        child.once('exit', function (code, signal) {
            resolve({ code: code, signal: signal });
        });
        try {
            service.pinRenderer(launch, stock.pin(launch, child.pid));
            assert.strictEqual(child.kill('SIGKILL'), true);
        } catch (error) {
            if (child.pid) child.kill('SIGKILL');
            reject(error);
        }
    }).then(function (exit) {
        assert.strictEqual(exit.code, null);
        assert.strictEqual(exit.signal, 'SIGKILL');
        return new Promise(function (resolve, reject) {
            server.once('error', reject);
            server.listen(0, '127.0.0.1', function () {
                var port = server.address().port;
                resolve(waitingRecovery.open({ ota: options, developerSkillRoot: developerRoot,
                    socketDirectory: scratch, timeoutMs: 8000, skillsServicePort: port,
                    systemManagerPort: port, terminateStoppedStartup: true
                }));
            });
        });
    }).then(function (controller) {
        return controller.recover().then(function (pending) {
            assert.strictEqual(pending.state, 'rollback-pending');
            assert.strictEqual(fs.existsSync(alias), true);
            assert.deepStrictEqual(requests, ['GET /skill/list']);
            // The fixture models independent cleanup with admission quiesced.
            registration.remove(developerRoot, launch.loadedDirectory);
            listed = false;
            return controller.recover();
        });
    }).then(function (result) {
        assert.strictEqual(result.state, 'baseline-restored');
        assert.strictEqual(result.rollbackEvidence.rendererExitVerified, true);
        assert.strictEqual(result.rollbackEvidence.rendererExitVerifiedBeforeCleanupTerminate, false);
        assert.strictEqual(result.rollbackEvidence.waitingScreenRecheckedAfterExitProof, true);
        assert.strictEqual(visible, true);
        assert.strictEqual(fs.existsSync(alias), false);
        assert.deepStrictEqual(requests, ['GET /skill/list', 'GET /skill/list']);
        server.close();
        fence.hold = hold;
    }).catch(function (error) {
        fence.hold = hold;
        if (server.listening) server.close();
        throw error;
    });
}

function checkColdMaintenance() {
    var options = state('cold-maintenance');
    var developerRoot = path.join(scratch, 'cold-dev');
    fs.mkdirSync(developerRoot, 448);
    var service = ota.open(options);
    var launch = service.begin(fixture.packets[0], boot);
    service.pinRenderer(launch, identity(launch));
    var alias = registration.location(developerRoot);
    fs.symlinkSync(launch.loadedDirectory, alias);
    assert.strictEqual(service.selection().state, 'rollback-pending');
    var prepare = fence.prepare;
    var config = { ota: options, developerSkillRoot: developerRoot, skillsServicePort: 8779, systemManagerPort: 8585 };
    return service.armMaintenance(boot, launch.launchId).then(function () {
        return waitingRecovery.beforeNativeStart(config).then(function () {
            throw new Error('Expected maintenance without a fence to be refused.');
        }, function () {
            assert.strictEqual(fs.existsSync(alias), true);
        });
    }).then(function () {
        fence.prepare = function () { return '/fixture/fenced/system-manager.json'; };
        config.registryFenceRoot = '/fixture/fenced';
        return waitingRecovery.beforeNativeStart(config);
    }).then(function (receipt) {
        fence.prepare = prepare;
        assert.strictEqual(receipt.nativeConfig, '/fixture/fenced/system-manager.json');
        assert.strictEqual(receipt.maintenanceApplied, true);
        assert.strictEqual(receipt.aliasRemoved, true);
        assert.strictEqual(receipt.launchId, launch.launchId);
        assert.strictEqual(fs.existsSync(alias), false);
        assert.strictEqual(service.selection().state, 'rollback-pending');
    });
}

Promise.resolve().then(checkConfirmation).then(checkTimeout).then(checkRestart)
    .then(checkLegacyFileFlags).then(checkStockTransport).then(checkStoppedRendererRecovery)
    .then(checkColdMaintenance).then(function () {
    console.log(JSON.stringify({ mode: args[0], arch: process.arch, node: process.version,
        signatureRefusal: true, confirmedOnReopen: true, timeoutRestored: true,
        replayRefused: true, interruptedBootRestored: true, legacyFlagsSymlinkRefused: true,
        stockTransportConfirmed: true, stoppedRendererPendingUntilIndependentCleanup: true,
        coldMaintenanceRetiredExactAliasBeforeAdmission: true }));
}, function (error) {
    console.error(error.stack);
    process.exitCode = 1;
});
