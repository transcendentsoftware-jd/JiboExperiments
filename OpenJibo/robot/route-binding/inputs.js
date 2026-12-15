"use strict";

var fs = require("fs");
var constants = require("constants");
var crypto = require("crypto");

function file(path, confidential) {
  var fd = fs.openSync(path, constants.O_RDONLY | constants.O_NOFOLLOW | constants.O_NONBLOCK);
  try {
    var info = fs.fstatSync(fd);
    if (!info.isFile() || info.nlink !== 1 || info.size > 1048576 || confidential &&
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
    return data;
  } finally {
    fs.closeSync(fd);
  }
}

function pinned(path, expected) {
  var bytes = file(path, true);
  if (crypto.createHash("sha256").update(bytes).digest("hex") !== expected) {
    throw new Error("The active enrollment changed");
  }
  return JSON.parse(bytes.toString("utf8"));
}

function trust(path) {
  var ca = file(path, false).toString("ascii").match(/-----BEGIN CERTIFICATE-----[\s\S]+?-----END CERTIFICATE-----/g);
  if (!ca) throw new Error("No certificates in the configured trust bundle");
  return ca;
}

module.exports = { file: file, pinned: pinned, trust: trust };
