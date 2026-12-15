"use strict";

var crypto = require("crypto");
var https = require("https");
var LIMIT = 65535;
var GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
var own = Object.prototype.hasOwnProperty;
var allocate = own.call(Buffer, "alloc") ? Buffer.alloc : function (size) { return new Buffer(size); };
var from = own.call(Buffer, "from") ? Buffer.from : function (value) { return new Buffer(value); };

function frame(opcode, data) {
  var size = data.length;
  if (size > LIMIT) throw new Error("WebSocket message exceeds the limit");
  var offset = size < 126 ? 2 : 4;
  var result = allocate(offset + 4 + size);
  result[0] = 0x80 | opcode;
  result[1] = 0x80 | (size < 126 ? size : 126);
  if (offset === 4) result.writeUInt16BE(size, 2);
  var mask = crypto.randomBytes(4);
  mask.copy(result, offset);
  for (var i = 0; i < size; i++) result[offset + 4 + i] = data[i] ^ mask[i % 4];
  return result;
}

function channel(socket, head) {
  var buffered = allocate(0), parts = [], size = 0, fragmented = false;
  var queued = [], receiver, closed = false, ended = false, closeReceiver;
  function close() {
    if (closed) return;
    closed = true;
    socket.end(frame(8, allocate(0)));
    // Bound the close handshake even if the peer stops responding.
    var timer = setTimeout(function () { socket.destroy(); }, 1000);
    timer.unref();
  }
  function data(chunk) {
    if (closed) return;
    try {
      buffered = Buffer.concat([buffered, chunk]);
      while (buffered.length >= 2 && !closed) {
        var first = buffered[0], second = buffered[1];
        var fin = Boolean(first & 0x80), opcode = first & 15;
        var length = second & 127, offset = 2;
        if ((first & 0x70) || (second & 0x80) || length === 127) throw new Error();
        if (length === 126) {
          if (buffered.length < 4) return;
          length = buffered.readUInt16BE(2);
          if (length < 126) throw new Error();
          offset = 4;
        }
        if (opcode >= 8 && (!fin || length > 125)) throw new Error();
        if (buffered.length < offset + length) return;
        var payload = buffered.slice(offset, offset + length);
        buffered = buffered.slice(offset + length);
        if (opcode === 8) { close(); return; }
        if (opcode === 9) { socket.write(frame(10, payload)); continue; }
        if (opcode === 10) continue;
        if (opcode !== (fragmented ? 0 : 1)) throw new Error();
        size += length;
        if (size > LIMIT) throw new Error();
        parts.push(payload);
        fragmented = !fin;
        if (!fin) continue;
        var message = Buffer.concat(parts).toString("utf8");
        parts = [];
        size = 0;
        if (receiver) receiver(message);
        else {
          if (queued.length >= 4) throw new Error();
          queued.push(message);
        }
      }
    } catch (_) {
      closed = true;
      socket.destroy();
    }
  }
  socket.on("error", function () { closed = true; });
  socket.on("close", function () {
    closed = ended = true;
    if (closeReceiver) closeReceiver();
  });
  socket.on("data", data);
  if (head.length) data(head);
  return {
    close: close,
    onClose: function (callback) {
      if (ended) process.nextTick(callback);
      else closeReceiver = callback;
    },
    send: function (message) {
      if (closed) throw new Error("WebSocket is closed");
      if (typeof message !== "string") throw new Error("Expected a text message");
      socket.write(frame(1, from(message)));
    },
    onMessage: function (callback) {
      receiver = callback;
      var waiting = queued;
      queued = [];
      waiting.forEach(callback);
    }
  };
}

function open(options, timeout) {
  return new Promise(function (resolve, reject) {
    var key = crypto.randomBytes(16).toString("base64");
    var expected = crypto.createHash("sha1").update(key + GUID).digest("base64");
    options.headers.connection = "Upgrade";
    options.headers.upgrade = "websocket";
    options.headers["sec-websocket-key"] = key;
    options.headers["sec-websocket-version"] = "13";
    var request = https.request(options);
    var timer = setTimeout(function () {
      request.abort();
      reject(new Error("WebSocket handshake timed out"));
    }, timeout);
    request.on("upgrade", function (response, socket, head) {
      clearTimeout(timer);
      if (response.statusCode !== 101 || response.headers["sec-websocket-accept"] !== expected ||
          String(response.headers.upgrade).toLowerCase() !== "websocket" ||
          !String(response.headers.connection).toLowerCase().split(/\s*,\s*/).some(function (part) {
            return part === "upgrade";
          }) || response.headers["sec-websocket-extensions"] || response.headers["sec-websocket-protocol"]) {
        socket.destroy();
        reject(new Error("Invalid WebSocket handshake"));
        return;
      }
      resolve(channel(socket, head));
    });
    request.on("response", function (response) {
      clearTimeout(timer);
      request.abort();
      reject(new Error("WebSocket handshake returned HTTP " + response.statusCode));
    });
    request.on("error", function () {
      clearTimeout(timer);
      reject(new Error("WebSocket transport failed"));
    });
    request.end();
  });
}

module.exports = { open: open };
