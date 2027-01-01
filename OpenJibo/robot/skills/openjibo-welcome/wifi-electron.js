'use strict';

var net = require('net');
var fs = require('fs');
var directory = '/run/openjibo-oobe';
var socketPath = directory + '/provisioning.sock';

function exchange(action, onMessage, fail) {
    var parent = fs.lstatSync(directory);
    var endpoint = fs.lstatSync(socketPath);
    var uid = process.getuid();
    if (!parent.isDirectory() || parent.uid !== uid || (parent.mode & 63) !== 0 ||
        !endpoint.isSocket() || endpoint.uid !== uid || (endpoint.mode & 63) !== 0) {
        throw new Error('Provisioning endpoint is unavailable');
    }
    var socket = net.connect(socketPath);
    var buffer = '';
    socket.setEncoding('utf8');
    socket.on('connect', function () {
        socket.write(action + '\n');
    });
    socket.on('data', function (chunk) {
        buffer += chunk;
        var end;
        while ((end = buffer.indexOf('\n')) !== -1 && end <= 256) {
            var line = buffer.slice(0, end);
            buffer = buffer.slice(end + 1);
            try { onMessage(JSON.parse(line), socket); }
            catch (_) { socket.destroy(); fail(); return; }
        }
        if (buffer.length > 256) { socket.destroy(); fail(); }
    });
    socket.once('error', fail);
    socket.once('close', fail);
    return socket;
}

function createElectronEnrollment() {
    function recover() {
        return new Promise(function (resolve, reject) {
            function fail() { reject(new Error('Provisioning recovery could not be verified')); }
            var socket = exchange('recover', function (message) {
                if (message.baselineRestored === true) resolve({ baselineRestored: true });
                else fail();
                socket.destroy();
            }, fail);
            socket.setTimeout(15000, function () { socket.destroy(); });
        });
    }

    function start(checkpoint, notify) {
        if (!checkpoint || checkpoint.welcomeCheckpoint !== 'wifi-verified') {
            return Promise.reject(new Error('Provisioning start refused'));
        }
        return new Promise(function (resolve, reject) {
            var ready = false;
            var stopped = false;
            function fail() {
                if (stopped) return;
                stopped = true;
                if (ready) notify('stopped');
                else reject(new Error('Provisioning did not reach readiness'));
            }
            var socket = exchange('wifi-verified', function (message) {
                if (message.routeSession === 'ready') {
                    socket.setTimeout(0);
                    ready = true;
                    notify('ready');
                    resolve();
                } else if (ready && message.routeSession === 'reconnecting') {
                    notify('reconnecting');
                }
            }, fail);
            socket.setTimeout(15000, function () { socket.destroy(); });
        });
    }

    return { start: start, recover: recover, rollback: recover };
}

module.exports = { createElectronEnrollment: createElectronEnrollment, directory: directory };
