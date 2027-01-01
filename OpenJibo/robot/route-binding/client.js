"use strict";

// Runs under the study image's Node 4.1.2 and stock Electron's Node mode.
var crypto = require("crypto");
var https = require("https");
var strictUrl = require("url");
var WebSocket = require("./websocket");

var operations = {
  notification: { target: "Notification_20150505.NewRobotToken", scope: "us-east-1" },
  hub: { target: "Account_20160715.CreateHubToken", scope: "api" }
};

function origin(value, protocol) {
  if (typeof value !== "string" ||
      !/^(https|wss):\/\/[a-zA-Z0-9.-]+(:[0-9]{1,5})?\/?$/.test(value)) {
    throw new Error("Expected an explicit TLS origin");
  }
  var parsed = strictUrl.parse(value);
  var labels = parsed.hostname.split(".");
  var validName = parsed.hostname.length <= 253 && labels.every(function (label) {
    return /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label);
  });
  if (!validName || parsed.protocol !== protocol || parsed.port &&
      (Number(parsed.port) < 1 || Number(parsed.port) > 65535)) {
    throw new Error("Invalid TLS route");
  }
  return parsed;
}

function validate(config, credentials) {
  var access = credentials && credentials.accessKeyId;
  var secret = credentials && credentials.secretAccessKey;
  if (!config || typeof config.deviceId !== "string" || !/^[a-zA-Z0-9_.:-]{1,128}$/.test(config.deviceId) ||
      typeof access !== "string" || !/^[!-~]{1,128}$/.test(access) || /[/,]/.test(access) ||
      typeof secret !== "string" || !/^[!-~]{16,256}$/.test(secret)) {
    throw new Error("Expected an enrolled device and issued credentials");
  }
  return {
    api: origin(config.apiOrigin, "https:"),
    hub: origin(config.hubOrigin, "wss:"),
    notification: origin(config.notificationOrigin, "wss:")
  };
}

function hash(value) {
  return crypto.createHash("sha256").update(value).digest("hex");
}

function hmac(key, value) {
  return crypto.createHmac("sha256", key).update(value).digest();
}

function signedHeaders(api, credentials, operation, body, now) {
  var stamp = now.toISOString().replace(/[:-]|\.\d{3}/g, "");
  var date = stamp.slice(0, 8);
  var scope = [date, operation.scope, "jibo", "aws4_request"];
  var headers = {
    "host": api.host,
    "x-amz-content-sha256": hash(body),
    "x-amz-date": stamp,
    "x-amz-target": operation.target
  };
  var names = Object.keys(headers).sort();
  var canonical = names.map(function (name) { return name + ":" + headers[name] + "\n"; }).join("");
  var requestHash = hash(["POST", "/", "", canonical, names.join(";"), headers["x-amz-content-sha256"]].join("\n"));
  var key = scope.reduce(hmac, "AWS4" + credentials.secretAccessKey);
  var signature = hmac(key, ["AWS4-HMAC-SHA256", stamp, scope.join("/"), requestHash].join("\n")).toString("hex");
  headers.authorization = "AWS4-HMAC-SHA256 Credential=" + credentials.accessKeyId + "/" +
    scope.join("/") + ", SignedHeaders=" + names.join(";") + ", Signature=" + signature;
  headers["content-type"] = "application/json";
  headers["content-length"] = Buffer.byteLength(body);
  return headers;
}

function transportOptions(route, tls) {
  return {
    hostname: route.hostname,
    port: route.port || 443,
    servername: route.hostname,
    rejectUnauthorized: true,
    secureProtocol: "TLSv1_2_method",
    ca: tls.ca,
    agent: false
  };
}

function tokenRequest(route, config, credentials, operation, tls) {
  var body = JSON.stringify({ deviceId: config.deviceId });
  var options = transportOptions(route, tls);
  options.method = "POST";
  options.path = "/";
  options.headers = signedHeaders(route, credentials, operation, body, new Date());
  return new Promise(function (resolve, reject) {
    var timer = setTimeout(function () { request.abort(); reject(new Error("Token request timed out")); }, tls.timeout);
    var request = https.request(options, function (response) {
      if (response.statusCode !== 200) {
        clearTimeout(timer);
        request.abort();
        reject(new Error("Token request returned HTTP " + response.statusCode));
        return;
      }
      var chunks = [], size = 0;
      response.on("data", function (chunk) {
        size += chunk.length;
        if (size > 65536) {
          clearTimeout(timer);
          request.abort();
          reject(new Error("Token response exceeded the size limit"));
          return;
        }
        chunks.push(chunk);
      });
      response.on("end", function () {
        clearTimeout(timer);
        try {
          var token = JSON.parse(Buffer.concat(chunks).toString("utf8")).token;
          if (typeof token !== "string" || !/^[a-zA-Z0-9._~-]{1,4096}$/.test(token)) throw new Error();
          resolve(token);
        } catch (_) {
          reject(new Error("Invalid issued token"));
        }
      });
      response.on("error", fail);
    });
    function fail(error) {
      clearTimeout(timer);
      var code = error && /^[A-Z0-9_]{1,64}$/.test(error.code) ? " (" + error.code + ")" : "";
      reject(new Error("Token transport failed" + code));
    }
    request.on("error", fail);
    request.end(body);
  });
}

function open(route, path, bearer, tls) {
  var options = transportOptions(route, tls);
  options.path = path;
  options.headers = { host: route.host };
  if (bearer) options.headers.authorization = "Bearer " + bearer;
  return WebSocket.open(options, tls.timeout);
}

function connect(config, credentials, options) {
  var routes = validate(config, credentials);
  options = options || {};
  var tls = { ca: options.ca, timeout: options.timeout || 8000 };
  if (!Number.isFinite(tls.timeout) || tls.timeout < 100 || tls.timeout > 60000) {
    throw new Error("Invalid route deadline");
  }
  var channels = {};
  function close() {
    Object.keys(channels).forEach(function (name) { channels[name].close(); });
  }
  var hubToken;
  return tokenRequest(routes.api, config, credentials, operations.notification, tls).then(function (robotToken) {
    return open(routes.notification, "/" + encodeURIComponent(robotToken), null, tls);
  }).then(function (notification) {
    channels.notification = notification;
    return tokenRequest(routes.api, config, credentials, operations.hub, tls);
  }).then(function (token) {
    hubToken = token;
    return open(routes.hub, "/v1/listen", hubToken, tls);
  }).then(function (listen) {
    channels.listen = listen;
    return open(routes.hub, "/v1/proactive", hubToken, tls);
  }).then(function (proactive) {
    channels.proactive = proactive;
    return { channels: channels, close: close };
  }).catch(function (error) {
    close();
    throw error;
  });
}

module.exports = { connect: connect };
