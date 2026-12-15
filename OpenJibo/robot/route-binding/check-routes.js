"use strict";

var client = require("./client");
var inputs = require("./inputs");

function main() {
  if (process.argv.length !== 4 && process.argv.length !== 5) {
    throw new Error("Usage: node check-routes.js routes.json credentials.json [ca-bundle.pem]");
  }
  var config = JSON.parse(inputs.file(process.argv[2], false));
  var credentials = JSON.parse(inputs.file(process.argv[3], true));
  var ca = process.argv[4] && inputs.trust(process.argv[4]);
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
