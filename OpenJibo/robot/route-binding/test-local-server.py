"""Pass the owned ARM client through a local TLS gateway to an Open Jibo lab server."""
import json
import os
from pathlib import Path
import shutil
import socket
import socketserver
import ssl
import subprocess
import sys
import tempfile
import threading
import time

HOSTS = ("api.openjibo.com", "neohub.openjibo.com", "open-jibo-socket.openjibo.com")


class Tunnel(socketserver.BaseRequestHandler):
    def handle(self):
        with self.server.context.wrap_socket(self.request, server_side=True) as peer:
            with socket.create_connection(("127.0.0.1", 8080), timeout=5) as upstream:
                peer.settimeout(5)
                incoming = b""
                while b"\r\n\r\n" not in incoming and len(incoming) < 32768:
                    chunk = peer.recv(4096)
                    if not chunk:
                        return
                    incoming += chunk
                if b"\r\n\r\n" not in incoming:
                    return
                head, body = incoming.split(b"\r\n\r\n", 1)
                headers = [line for line in head.split(b"\r\n")
                           if not line.lower().startswith(b"x-forwarded-proto:")]
                upstream.sendall(b"\r\n".join([*headers, b"X-Forwarded-Proto: https", b"", body]))
                peer.settimeout(None)
                def pump(source, target):
                    try:
                        while True:
                            data = source.recv(65536)
                            if not data:
                                break
                            target.sendall(data)
                    except OSError:
                        pass
                    finally:
                        try:
                            target.shutdown(socket.SHUT_WR)
                        except OSError:
                            pass

                request = threading.Thread(target=pump, args=(peer, upstream), daemon=True)
                request.start()
                pump(upstream, peer)
                request.join(timeout=2)


class Gateway(socketserver.ThreadingTCPServer):
    daemon_threads = True


def main(stock, source, stock_ca, input_file):
    assert {entry.name for entry in Path("/sys/class/net").iterdir()} == {"lo"}
    credentials = json.loads(input_file.read_text())
    env = dict(os.environ, QEMU_LD_PREFIX=str(stock),
               LD_LIBRARY_PATH=f"{stock}/usr/lib:{stock}/lib")
    with tempfile.TemporaryDirectory() as tmp:
        d = Path(tmp)
        for name in ("client.js", "websocket.js", "inputs.js", "check-routes.js"):
            shutil.copyfile(source / name, d / name)
        routes = d / "routes.json"
        routes.write_text(json.dumps({
            "deviceId": "Detached-Route-Study",
            "apiOrigin": "https://" + HOSTS[0],
            "hubOrigin": "wss://" + HOSTS[1],
            "notificationOrigin": "wss://" + HOSTS[2],
        }))
        enrolled = d / "issued.json"
        enrolled.touch(mode=0o600)
        enrolled.write_text(json.dumps(credentials))
        leaf, key, ca = d / "cert.pem", d / "key.pem", d / "ca.pem"
        subprocess.run(
            ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-sha256",
             "-days", "1", "-out", str(leaf), "-keyout", str(key),
             "-subj", "/CN=" + HOSTS[0], "-addext", "subjectAltName=" + ",".join("DNS:" + h for h in HOSTS)],
            check=True, capture_output=True,
        )
        ca.write_bytes(stock_ca.read_bytes() + b"\n" + leaf.read_bytes())
        with Path("/etc/hosts").open("a") as hosts:
            hosts.write("127.0.0.1 " + " ".join(HOSTS) + "\n")
        context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        context.minimum_version = context.maximum_version = ssl.TLSVersion.TLSv1_2
        context.load_cert_chain(leaf, key)
        names = []

        def record_sni(_, name, __):
            assert name in HOSTS
            names.append(name)

        context.set_servername_callback(record_sni)
        for _ in range(50):
            try:
                with socket.create_connection(("127.0.0.1", 8080), timeout=1):
                    break
            except OSError:
                time.sleep(0.2)
        else:
            raise RuntimeError("Local server did not listen on 8080")
        with Gateway(("127.0.0.1", 443), Tunnel) as server:
            server.context = context
            thread = threading.Thread(target=server.serve_forever, daemon=True)
            thread.start()
            command = [str(stock / "usr/bin/node"), str(d / "check-routes.js"),
                       str(routes), str(enrolled), str(ca)]
            try:
                successful = subprocess.run(command, env=env, text=True, capture_output=True, timeout=45)
                if successful.returncode:
                    raise RuntimeError("Open Jibo server refused the owned client: " + successful.stderr.strip())
                report = json.loads(successful.stdout)
                assert all(report[key] for key in ("api", "hubListen", "hubProactive", "notification"))
                assert names.count(HOSTS[0]) == 2 and names.count(HOSTS[1]) == 2 and names.count(HOSTS[2]) == 1
                enrolled.write_text(json.dumps({**credentials, "secretAccessKey": "invalid-synthetic-key"}))
                denied = subprocess.run(command, env=env, text=True, capture_output=True, timeout=15)
                assert denied.returncode and "Token request returned HTTP 401" in denied.stderr, denied.stderr
                print(json.dumps({"detachedServer": True, "tls": "1.2", "checks": report,
                                  "distinctTlsNames": sorted(set(names)), "wrongKeyRejected": True}, indent=2))
            finally:
                server.shutdown()
                thread.join()


if __name__ == "__main__":
    main(*(Path(arg) for arg in sys.argv[1:]))
