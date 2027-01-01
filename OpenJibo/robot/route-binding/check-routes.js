"use strict";

var fs = require("fs");
var constants = require("constants");
var client = require("./client");

function file(path, confidential) {
  var fd = fs.openSync(path, constants.O_RDONLY | constants.O_NOFOLLOW | constants.O_NONBLOCK);
  try {
    var info = fs.fstatSync(fd);
    if (!info.isFile() || info.size > 1048576 || confidential &&
        (info.uid !== process.getuid() || (info.mode & 63) !== 0)) {
      throw new Error("Invalid route input file");
    }
    var data = Buffer.alloc ? Buffer.alloc(info.size) : new Buffer(info.size);
    var offset = 0;
    while (offset < data.length) {
      var count = fs.readSync(fd, data, offset, data.length - offset, offset);
      if (count === 0) throw new Error("The input file changed");
      offset += count;
    }
    var after = fs.fstatSync(fd);
    if (after.size !== info.size || +after.mtime !== +info.mtime) throw new Error("The input file changed");
    return data.toString("utf8");
  } finally {
    fs.closeSync(fd);
  }
}

function main() {
  if (process.argv.length !== 4 && process.argv.length !== 5) {
    throw new Error("Usage: node check-routes.js routes.json credentials.json [ca-bundle.pem]");
  }
  var config = JSON.parse(file(process.argv[2], false));
  var credentials = JSON.parse(file(process.argv[3], true));
  var ca = process.argv[4] && file(process.argv[4], false)
    .match(/-----BEGIN CERTIFICATE-----[\s\S]+?-----END CERTIFICATE-----/g);
  if (process.argv[4] && !ca) throw new Error("No certificates in the configured trust bundle");
  return client.connect(config, credentials, { ca: ca || undefined }).then(function (binding) {
    binding.close();
    console.log(JSON.stringify({ api: true, hubListen: true, hubProactive: true, notification: true }));
  });
}

try {
  main().catch(function (error) {
    console.error(error.message);
    process.exitCode = 1;
  });
} catch (_) {
  console.error("Invalid route or enrollment input. No connection was opened.");
  process.exitCode = 1;
}
