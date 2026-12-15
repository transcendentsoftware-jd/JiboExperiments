"use strict";

var client = require("./client");
var inputs = require("./inputs");

function main(args) {
  var profile = args[0], credentials = args[1], ca = inputs.trust(args[2]);
  var profileSha = args[3], credentialsSha = args[4];
  var active, timer, stopped = false, delay = 500;

  function report(state) {
    console.log(JSON.stringify({ routeSession: state }));
  }

  function stop() {
    if (stopped) return;
    stopped = true;
    clearInterval(watch);
    clearTimeout(timer);
    report("stopped");
    if (active) {
      active.close();
      // End pending handles before the rollback lease is released.
      setTimeout(function () { process.exit(0); }, 1100);
    } else {
      process.exit(0);
    }
  }

  function reconnect() {
    if (stopped || timer) return;
    var previous = active;
    active = null;
    timer = setTimeout(function () { timer = null; open(); }, delay);
    delay = Math.min(delay * 2, 8000);
    if (previous) previous.close();
    report("reconnecting");
  }

  function validate() {
    return [inputs.pinned(profile, profileSha), inputs.pinned(credentials, credentialsSha)];
  }

  function open() {
    var values;
    try {
      values = validate();
    } catch (_) {
      stop();
      return;
    }
    client.connect(values[0], values[1], { ca: ca }).then(function (binding) {
      if (stopped) {
        binding.close();
        return;
      }
      active = binding;
      delay = 500;
      Object.keys(binding.channels).forEach(function (name) {
        var channel = binding.channels[name];
        channel.onMessage(function () {});
        channel.onClose(function () {
          if (active === binding) reconnect();
        });
      });
      report("ready");
    }, reconnect);
  }

  var watch = setInterval(function () {
    try { validate(); } catch (_) { stop(); }
  }, 250);
  process.once("SIGTERM", stop);
  process.once("SIGINT", stop);
  open();
}

try {
  main(process.argv.slice(2));
} catch (_) {
  console.error("Route session could not start.");
  process.exitCode = 1;
}
