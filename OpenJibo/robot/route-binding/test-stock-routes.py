"""Loopback protocol fixture for the owned route client and stock ARM Node."""
import base64
import hashlib
import hmac
import http.server
import json
import os
from pathlib import Path
import queue
import re
import secrets
import socket
import ssl
import struct
import subprocess
import sys
import tempfile
import threading
import time

TARGETS = {
    "Notification_20150505.NewRobotToken": ("us-east-1", "notification"),
    "Account_20160715.CreateHubToken": ("api", "hub"),
}
FIXTURE = "Detached-Route-Study"
CREDENTIALS = {"accessKeyId": "LAB" + secrets.token_hex(12),
               "secretAccessKey": secrets.token_hex(24)}
TOKENS = {kind: secrets.token_urlsafe(24) for kind in ("notification", "hub")}
SIGNED = "host;x-amz-content-sha256;x-amz-date;x-amz-target"


def sha(data):
    return hashlib.sha256(data).hexdigest()


def verified(headers, payload):
    match = re.fullmatch(
        r"AWS4-HMAC-SHA256 Credential=([^, ]+), SignedHeaders=([^, ]+), Signature=([a-f0-9]{64})",
        headers.get("Authorization", ""),
    )
    target = headers.get("X-Amz-Target", "")
    if not match or target not in TARGETS:
        return None
    credential, fields, signature = match.groups()
    stamp = headers.get("X-Amz-Date", "")
    if not re.fullmatch(r"\d{8}T\d{6}Z", stamp):
        return None
    scope = [stamp[:8], TARGETS[target][0], "jibo", "aws4_request"]
    if credential != "/".join([CREDENTIALS["accessKeyId"], *scope]) or fields != SIGNED:
        return None
    digest = sha(payload)
    if not hmac.compare_digest(headers.get("X-Amz-Content-Sha256", ""), digest):
        return None
    values = "".join(f"{name}:{headers[name]}\n" for name in SIGNED.split(";"))
    canonical = "\n".join(["POST", "/", "", values, SIGNED, digest])
    signed = "\n".join(["AWS4-HMAC-SHA256", stamp, "/".join(scope), sha(canonical.encode())])
    key = ("AWS4" + CREDENTIALS["secretAccessKey"]).encode()
    for element in scope:
        key = hmac.digest(key, element.encode(), "sha256")
    if hmac.compare_digest(signature, hmac.new(key, signed.encode(), "sha256").hexdigest()):
        return TARGETS[target][1]
    return None


class Protocol(http.server.BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"

    def log_message(self, *args):
        pass

    def reply(self, status, value):
        payload = json.dumps(value).encode()
        self.send_response(status)
        self.send_header("Content-Length", str(len(payload)))
        self.send_header("Connection", "close")
        self.end_headers()
        self.wfile.write(payload)
        self.close_connection = True

    def endpoint(self, role):
        sni = self.connection.fixture_sni
        name = self.headers.get("Host", "").split(":")[0]
        return sni == name and name in self.server.hosts[role]

    def do_POST(self):
        size = int(self.headers.get("Content-Length", "0"))
        payload = self.rfile.read(min(size, 4096))
        if self.path != "/" or not self.endpoint("api"):
            self.reply(421, {})
            return
        kind = verified(self.headers, payload)
        if not kind or json.loads(payload) != {"deviceId": FIXTURE}:
            self.server.events.append("rejected-signature-or-identity")
            self.reply(401, {})
            return
        self.server.events.append("signed:" + kind)
        TOKENS[kind] = secrets.token_urlsafe(24)
        self.reply(200, {"token": TOKENS[kind]})

    def do_GET(self):
        if self.endpoint("notification") and self.path == "/" + TOKENS["notification"]:
            role = "notification"
        elif self.endpoint("hub") and self.path in ("/v1/listen", "/v1/proactive"):
            if self.headers.get("Authorization") != "Bearer " + TOKENS["hub"]:
                self.reply(401, {})
                return
            role = self.path[4:]
        else:
            self.reply(404, {})
            return
        key = self.headers.get("Sec-WebSocket-Key")
        if not key or self.headers.get("Upgrade", "").lower() != "websocket":
            self.reply(400, {})
            return
        accept = hashlib.sha1((key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11").encode()).digest()
        self.send_response(101)
        self.send_header("Connection", "Upgrade")
        self.send_header("Upgrade", "websocket")
        self.send_header("Sec-WebSocket-Accept", base64.b64encode(accept).decode())
        self.end_headers()
        self.server.events.append("upgrade:" + role)
        if self.server.session_mode:
            self.server.sockets[role] = self.connection
            try:
                self.connection.settimeout(20)
                self.rfile.read(1)
            except (TimeoutError, ConnectionError):
                pass
            finally:
                self.close_connection = True
            return
        try:
            self.connection.settimeout(5)
            if role == "notification":
                # Exercise buffering before the consumer registers its callback.
                self.send_json({"type": "LoopUpdated", "data": {"loopRevision": 1}})
                self.server.events.append("push:notification")
            else:
                data = self.receive_json()
                if role == "listen" and data["type"] == "CLIENT_ASR":
                    for kind in ("LISTEN", "EOS", "SKILL_ACTION"):
                        self.send_json({"type": kind, "transID": data["transID"]})
                elif role == "proactive" and data["type"] == "PROACTIVE":
                    context = self.receive_json()
                    assert context["type"] == "CONTEXT" and context["transID"] == data["transID"]
                    self.send_json({"type": "PROACTIVE", "transID": data["transID"], "final": True, "data": {}})
                else:
                    raise ValueError("Unexpected fixture message")
                self.server.events.append("turn:" + role)
            if self.rfile.read(1) == b"\x88":
                self.server.events.append("closed:" + role)
        except (TimeoutError, ConnectionError):
            pass
        finally:
            self.close_connection = True

    def send_json(self, value):
        data = json.dumps(value).encode()
        assert len(data) < 126
        self.wfile.write(bytes([0x81, len(data)]) + data)
        self.wfile.flush()

    def receive_json(self):
        opcode, size = self.rfile.read(2)
        assert opcode == 0x81 and size & 0x80
        size &= 0x7f
        if size == 126:
            size = struct.unpack("!H", self.rfile.read(2))[0]
        assert size <= 4096
        mask = self.rfile.read(4)
        masked = self.rfile.read(size)
        return json.loads(bytes(b ^ mask[i % 4] for i, b in enumerate(masked)))


PROBE = r"""
var fs = require("fs");
var config = JSON.parse(fs.readFileSync(process.argv[2]));
var credentials = JSON.parse(fs.readFileSync(process.argv[3]));
var ca = fs.readFileSync(process.argv[4], "ascii").match(/-----BEGIN CERTIFICATE-----[\s\S]+?-----END CERTIFICATE-----/g);
var mode = process.argv[5];
function receive(channel, count) {
  return new Promise(function (resolve, reject) {
    var values = [];
    var timer = setTimeout(function () { reject(new Error("Message deadline")); }, 4000);
    channel.onMessage(function (message) {
      values.push(JSON.parse(message));
      if (values.length === count) { clearTimeout(timer); resolve(values); }
    });
  });
}
if (mode === "bad-key") credentials.secretAccessKey = "wrong-fixture-credential";
if (mode === "bad-scheme") config.apiOrigin = "http://127.0.0.1";
if (mode === "wrong-name") config.apiOrigin = config.apiOrigin.replace(/api\.hosted-lab\.invalid/, "wrong-name.invalid");
if (mode === "wrong-hub") config.hubOrigin = config.apiOrigin.replace(/^https:/, "wss:");
var invalid = mode !== "positive", attempt;
try {
  attempt = require("./client").connect(config, credentials, { ca: ca, timeout: 3000 });
} catch (error) {
  attempt = Promise.reject(error);
}
attempt.then(function (binding) {
  if (invalid) { binding.close(); throw new Error("Invalid configuration opened routes"); }
  var channels = binding.channels;
  var work = Promise.all([receive(channels.notification, 1), receive(channels.listen, 3), receive(channels.proactive, 1)]);
  channels.listen.send(JSON.stringify({type:"CLIENT_ASR",transID:"route-listen",data:{text:"hello"}}));
  channels.proactive.send(JSON.stringify({type:"PROACTIVE",transID:"route-proactive",data:{}}));
  channels.proactive.send(JSON.stringify({type:"CONTEXT",transID:"route-proactive",data:{}}));
  return work.then(function (replies) {
    binding.close();
    if (replies[0][0].type !== "LoopUpdated" ||
        replies[1].map(function (value) { return value.type; }).join(",") !== "LISTEN,EOS,SKILL_ACTION" ||
        replies[1].some(function (value) { return value.transID !== "route-listen"; }) ||
        replies[2][0].type !== "PROACTIVE" || replies[2][0].final !== true ||
        replies[2][0].transID !== "route-proactive") throw new Error("Unexpected protocol exchange");
    console.log(JSON.stringify({positive:true, arch:process.arch, node:process.version,
        notificationPush:true, listenTurn:true, proactiveTurn:true}));
  }, function (error) { binding.close(); throw error; });
}, function (error) {
  if (!invalid) throw error;
  console.log(JSON.stringify({rejected:true, reason:error.message}));
}).catch(function (error) {
  console.error(error.message);
  process.exitCode = 1;
});
"""


def handoff_test(directory, stock, source, ca, config, env, server):
    root, journal = directory / "copy", directory / "journal"
    root.mkdir(mode=0o700)
    journal.mkdir(mode=0o700)
    mode = root / "var/jibo/mode.json"
    mode.parent.mkdir(parents=True)
    mode.write_bytes(b'{"mode":"oobe"}\n')
    service = root / "usr/local/etc/jibo-server-service.json"
    service.parent.mkdir(parents=True)
    service.write_bytes(b'{"NotificationSubsystem":{"registryPort":8181}}\n')
    prior = {path.relative_to(root): path.read_bytes() for path in (mode, service)}
    plan = directory / "issued.json"
    plan.write_text(json.dumps({
        "credentials": {**CREDENTIALS, "region": "lab"},
        "mode": "oobe",
        "routeBinding": config,
    }))
    plan.chmod(0o600)
    script = source.parent / "startup-launcher/offline_provisioning.py"
    args = ["--root", str(root), "--state", str(journal)]

    def command(action, *extra):
        return [sys.executable, str(script), action, *args, *extra]

    def call(action, *extra, okay=True):
        result = subprocess.run(command(action, *extra), capture_output=True, text=True, env=env, timeout=15)
        assert (result.returncode == 0) == okay, result.stderr
        return json.loads(result.stdout) if okay else None

    node_options = ("--node", str(stock / "usr/bin/node"), "--ca", str(ca))
    assert call("prepare", "--input", str(plan))["ownedRouteHandoff"]
    call("handoff", *node_options, okay=False)
    assert call("apply")["candidateInstalled"]
    assert not (root / "usr/local/etc/jibo-jetstream-service.json").exists()
    server.session_mode = True
    cursor = len(server.events)
    process = subprocess.Popen(command("handoff", *node_options), env=env, stdout=subprocess.PIPE,
                               stderr=subprocess.PIPE, text=True)
    events = queue.Queue()

    def collect():
        for line in process.stdout:
            events.put(json.loads(line)["routeSession"])

    reader = threading.Thread(target=collect, daemon=True)
    reader.start()
    try:
        assert events.get(timeout=10) == "ready"
        call("handoff", *node_options, okay=False)
        server.sockets["listen"].shutdown(socket.SHUT_RDWR)
        assert events.get(timeout=5) == "reconnecting"
        assert events.get(timeout=10) == "ready"
        current = server.events[cursor:]
        for route in ("signed:notification", "signed:hub", "upgrade:notification",
                      "upgrade:listen", "upgrade:proactive"):
            assert current.count(route) == 2, current
        assert call("rollback")["baselineRestored"]
        assert events.get(timeout=5) == "stopped"
        assert process.wait(timeout=5) == 0, process.stderr.read()
        assert {p.relative_to(root): p.read_bytes() for p in root.rglob("*") if p.is_file()} == prior
        assert call("rollback")["baselineRestored"]
        call("handoff", *node_options, okay=False)
        assert server.events[cursor:] == current
        return {"beforeEnrollmentRefused": True, "duplicateSessionRefused": True,
                "abruptDisconnectReconnected": True, "freshTokenPairs": 2,
                "sessionExitedBeforeRestore": True, "restoredByteForByte": True,
                "handoffAfterRollbackRefused": True}
    finally:
        if process.poll() is None:
            process.kill()
            process.wait(timeout=3)


def main(stock, source, stock_ca, lifecycle=False):
    assert {entry.name for entry in Path("/sys/class/net").iterdir()} == {"lo"}
    assert sha(stock_ca.read_bytes()) == "5eaf4cdd1bd21550a1642094ff748a42e1c72f9a129e27e0c1d2072464770e6e"
    hosts = {role: [f"{role}.{provider}.invalid" for provider in ("hosted-lab", "self-hosted-lab")]
             for role in ("api", "hub", "notification")}
    all_hosts = [name for group in hosts.values() for name in group]
    env = dict(os.environ, QEMU_LD_PREFIX=str(stock),
               LD_LIBRARY_PATH=f"{stock}/usr/lib:{stock}/lib")
    with tempfile.TemporaryDirectory() as tmp:
        d = Path(tmp)
        for name in ("client.js", "websocket.js"):
            (d / name).write_bytes((source / name).read_bytes())
        (d / "probe.js").write_text(PROBE)
        credentials = d / "credentials.json"
        credentials.write_text(json.dumps(CREDENTIALS))
        credentials.chmod(0o600)
        certificate, key, ca = d / "leaf.pem", d / "key.pem", d / "trust.pem"
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-sha256",
             "-days", "1", "-out", str(certificate), "-keyout", str(key),
             "-subj", f"/CN={all_hosts[0]}", "-addext", "subjectAltName=" +
             ",".join("DNS:" + host for host in all_hosts)],
            check=True, capture_output=True,
        )
        ca.write_bytes(stock_ca.read_bytes() + b"\n" + certificate.read_bytes())
        with Path("/etc/hosts").open("a") as entries:
            entries.write("127.0.0.1 " + " ".join([*all_hosts, "wrong-name.invalid"]) + "\n")
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.minimum_version = context.maximum_version = ssl.TLSVersion.TLSv1_2
        context.load_cert_chain(certificate, key)

        def record_sni(socket, name, _):
            socket.fixture_sni = name

        context.set_servername_callback(record_sni)
        with http.server.ThreadingHTTPServer(("127.0.0.1", 0), Protocol) as server:
            server.socket = context.wrap_socket(server.socket, server_side=True)
            server.hosts = hosts
            server.events = []
            server.session_mode = False
            server.sockets = {}
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            port = server.server_port

            def run(index, mode, trust=ca):
                routes = d / "routes.json"
                routes.write_text(json.dumps({
                    "deviceId": FIXTURE,
                    "apiOrigin": f"https://{hosts['api'][index]}:{port}",
                    "hubOrigin": f"wss://{hosts['hub'][index]}:{port}",
                    "notificationOrigin": f"wss://{hosts['notification'][index]}:{port}",
                }))
                result = subprocess.run(
                    [str(stock / "usr/bin/node"), str(d / "probe.js"), str(routes),
                     str(credentials), str(trust), mode],
                    env=env, capture_output=True, text=True, timeout=15,
                )
                assert result.returncode == 0, result.stderr
                report = json.loads(result.stdout)
                if mode == "positive":
                    assert report["arch"] == "arm" and report["node"] == "v4.1.2", report
                return report

            try:
                positive = [run(index, "positive") for index in (0, 1)]
                start = len(server.events)
                assert run(0, "untrusted", stock_ca)["reason"].startswith("Token transport failed")
                assert run(0, "wrong-name")["reason"].startswith("Token transport failed")
                assert run(0, "bad-scheme")["reason"] == "Expected an explicit TLS origin"
                assert len(server.events) == start
                assert run(0, "bad-key")["reason"] == "Token request returned HTTP 401"
                assert server.events[start:] == ["rejected-signature-or-identity"]
                for event in ("signed:hub", "signed:notification", "upgrade:listen", "upgrade:proactive",
                              "upgrade:notification", "push:notification", "turn:listen", "turn:proactive"):
                    assert server.events.count(event) == 2, (event, server.events)
                start = len(server.events)
                assert run(0, "wrong-hub")["reason"] == "WebSocket handshake returned HTTP 404"
                deadline = time.monotonic() + 2
                while "closed:notification" not in server.events[start:] and time.monotonic() < deadline:
                    time.sleep(0.02)
                assert "closed:notification" in server.events[start:]
                report = {"isolated": True, "tls": "1.2", "providerProfiles": positive,
                          "untrustedRejected": True, "wrongHostnameRejected": True, "httpRejected": True,
                          "credentialRejected": True, "partialBindingClosed": True,
                          "events": server.events}
                if lifecycle:
                    report["conversionHandoff"] = handoff_test(d, stock, source, ca, json.loads(
                        (d / "routes.json").read_text()), env, server)
                print(json.dumps(report, indent=2))
            finally:
                server.shutdown()
                thread.join()


if __name__ == "__main__":
    main(*(Path(value) for value in sys.argv[1:4]), lifecycle="--handoff" in sys.argv[4:])
