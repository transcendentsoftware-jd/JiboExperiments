"""Attended temporary WPA Personal join on the study WLAN."""
from __future__ import print_function

import binascii
import hashlib
import json
import os
import re
import socket
import stat
import subprocess
import sys
import tempfile
import threading
import uuid


STATE_DIR = "/run/openjibo-wifi-trial"
CONTROL = "/run/wpa_supplicant/wlan0"
MODE_HASH = "eba308fe847adc94ed0511354e5ae803a226384840313c2f7dc148aa3ef5e427"
SSID = re.compile(r"[A-Za-z0-9_. -]{1,32}\Z")
KEY = re.compile(r"[ -~]{8,63}\Z")
HEX_KEY = re.compile(r"[0-9a-fA-F]{64}\Z")
TAG = re.compile(r"openjibo-trial-[0-9a-f]{32}\Z")
MAC = re.compile(r"(?:[0-9a-f]{2}:){5}[0-9a-f]{2}\Z")
ID = re.compile(r"[0-9]{1,10}\Z")
IDLE_STATES = ("SCANNING", "DISCONNECTED", "INACTIVE")

try:
    text_types = (basestring,)
    int_types = (int, long)
except NameError:
    text_types = (str,)
    int_types = (int,)


class TrialError(Exception):
    pass


def require(condition, code):
    if not condition:
        raise TrialError(code)


def nonnegative(value):
    return type(value) in int_types and value >= 0


def matches(pattern, value):
    return isinstance(value, text_types) and pattern.match(value) is not None


def ipv4(value):
    if not isinstance(value, text_types) or not re.match(r"(?:[0-9]{1,3}\.){3}[0-9]{1,3}\Z", value):
        return False
    parts = [int(part) for part in value.split(".")]
    return (all(part <= 255 for part in parts) and 0 < parts[0] < 224 and parts[0] != 127
            and parts[:2] != [169, 254] and value == ".".join(map(str, parts)))


def wlan_cidr(value):
    if not isinstance(value, text_types):
        return False
    address, separator, prefix = value.partition("/")
    return bool(separator and ipv4(address) and re.match(r"(?:[0-9]|[12][0-9]|3[0-2])\Z", prefix))


def global_wlan_addresses(output):
    addresses = re.findall(r"^[ \t]*inet ([0-9./]+)[ \t]+[^\n]*\bscope global\b", output, re.M)
    return [address for address in addresses if wlan_cidr(address)]


def derive_key(ssid, passphrase):
    require(matches(SSID, ssid), "unsupported-study-ssid")
    if matches(HEX_KEY, passphrase):
        return passphrase.lower()
    require(matches(KEY, passphrase), "invalid-passphrase")
    require(hasattr(hashlib, "pbkdf2_hmac"), "key-derivation-unavailable")
    return binascii.hexlify(hashlib.pbkdf2_hmac(
        "sha1", passphrase.encode("ascii"), ssid.encode("ascii"), 4096, 32)).decode("ascii")


def profile_ids(response):
    rows = response.splitlines()
    require(rows and rows[0] == "network id / ssid / bssid / flags", "unrecognized-profile-list")
    ids = []
    for row in rows[1:]:
        fields = row.split("\t")
        require(len(fields) == 4 and matches(ID, fields[0]) and fields[0] not in ids,
                "unrecognized-profile-list")
        ids.append(fields[0])
    return ids


def status_fields(response):
    fields = {}
    for row in response.splitlines():
        if "=" in row:
            key, value = row.split("=", 1)
            require(key not in fields, "unrecognized-supplicant-status")
            fields[key] = value
    require(fields.get("wpa_state"), "unrecognized-supplicant-status")
    return fields


def scan_names(response):
    rows = response.splitlines()
    require(rows and rows[0] == "bssid / frequency / signal level / flags / ssid",
            "scan-results-unavailable")
    names = []
    for row in rows[1:]:
        fields = row.split("\t")
        if len(fields) != 5:
            continue
        flags, ssid = fields[3:]
        if re.search(r"\[WPA2?-PSK(?:[+-][^\]]+)?\]", flags) and matches(SSID, ssid) and ssid not in names:
            names.append(ssid)
    return names


class WifiTrial(object):
    def __init__(self, request, read_link, journal, delete_address):
        self.request = request
        self.read_link = read_link
        self.journal = journal
        self.delete_address = delete_address

    def _ok(self, command):
        require(self.request(command) == "OK", "supplicant-command-refused")

    def _owned_id(self, state, ids=None):
        if ids is None:
            ids = profile_ids(self.request("LIST_NETWORKS"))
        found = []
        for network in ids:
            tag = self.request("GET_NETWORK " + network + " id_str")
            if tag in (state["token"], '"' + state["token"] + '"'):
                found.append(network)
        require(len(found) <= 1, "ownership-conflict")
        return found[0] if found else None

    def _read_baseline(self):
        require(self.request("PING") == "PONG", "supplicant-unavailable")
        link = self.read_link()
        require(not profile_ids(self.request("LIST_NETWORKS")), "profiles-already-present")
        require(self._supplicant_idle() and not link["addresses"], "wlan-baseline-not-idle")
        return link

    def _supplicant_idle(self):
        status = status_fields(self.request("STATUS"))
        return status["wpa_state"] in IDLE_STATES and "id" not in status

    def preflight(self):
        require(self.journal.load() is None, "recover-existing-trial-first")
        require(hasattr(hashlib, "pbkdf2_hmac"), "key-derivation-unavailable")
        link = self._read_baseline()
        return {"bootId": link["boot"], "wlanStation": link["station"],
                "profileCount": 0, "wlanAddressCount": 0, "supplicantPing": True}

    def scan(self):
        self._read_baseline()
        return {"networks": scan_names(self.request("SCAN_RESULTS"))}

    def begin(self, ssid, passphrase, router_cursor, expected_boot=None):
        require(self.journal.load() is None, "recover-existing-trial-first")
        require(isinstance(router_cursor, dict) and
                matches(re.compile(r"[A-Za-z0-9_.-]{1,64}\Z"), router_cursor.get("epoch")) and
                nonnegative(router_cursor.get("sequence")), "invalid-router-cursor")
        key = derive_key(ssid, passphrase)
        link = self._read_baseline()
        require(expected_boot is None or expected_boot == link["boot"], "study-boot-changed")
        state = {
            "token": "openjibo-trial-" + uuid.uuid4().hex,
            "boot": link["boot"], "station": link["station"], "ssid": ssid,
            "epoch": router_cursor["epoch"], "sequence": router_cursor["sequence"],
            "profile": None,
        }
        self.journal.save(state)
        try:
            network = self.request("ADD_NETWORK")
            require(matches(ID, network), "profile-allocation-unconfirmed")
            self._ok('SET_NETWORK ' + network + ' id_str "' + state["token"] + '"')
            require(self._owned_id(state) == network, "ownership-unconfirmed")
            state["profile"] = network
            self.journal.save(state)
            prefix = "SET_NETWORK " + network + " "
            self._ok(prefix + "ssid " + binascii.hexlify(ssid.encode("ascii")).decode("ascii"))
            self._ok(prefix + "key_mgmt WPA-PSK")
            self._ok(prefix + "psk " + key)
            require(self.read_link()["boot"] == state["boot"] and
                    profile_ids(self.request("LIST_NETWORKS")) == [network] and
                    self._owned_id(state) == network, "profile-set-changed")
            self._ok("ENABLE_NETWORK " + network)
        except TrialError:
            try:
                require(self.remove(state["token"])["baselineRestored"], "baseline-not-restored")
            except TrialError:
                raise TrialError("join-failed-recovery-pending")
            raise
        return {"trial": state["token"], "profileId": network, "wlanStation": state["station"]}

    def _state(self, token):
        state = self.journal.load()
        require(state is not None and matches(TAG, token) and token == state["token"], "unknown-trial")
        return state

    @staticmethod
    def _associated(state, status):
        return (status["wpa_state"] == "COMPLETED" and status.get("id") == state["profile"] and
                status.get("ssid") == state["ssid"])

    def _remember_rollback_address(self, state, ids, status, link):
        # The trial started with an empty WLAN. Only a sole address observed
        # while its tagged profile is associated can support early rollback.
        if (state.get("verifiedLease") or state.get("rollbackAddress") or ids != [state["profile"]] or
                not self._associated(state, status) or link["boot"] != state["boot"] or
                link["station"] != state["station"] or len(link["addresses"]) != 1):
            return
        cidr = link["addresses"][0]
        address = cidr.split("/")[0]
        if wlan_cidr(cidr) and status.get("ip_address", address) == address:
            state["rollbackAddress"] = cidr
            self.journal.save(state)

    def status(self, token, lease=None):
        state = self._state(token)
        link = self.read_link()
        require(state["boot"] == link["boot"] and state["station"] == link["station"], "wlan-identity-changed")
        network = state["profile"]
        ids = profile_ids(self.request("LIST_NETWORKS"))
        require(network is not None and self._owned_id(state, ids) == network, "ownership-unconfirmed")
        status = status_fields(self.request("STATUS"))
        associated = self._associated(state, status)
        address = lease.get("address") if isinstance(lease, dict) else None
        candidates = [cidr for cidr in link["addresses"] if cidr.split("/")[0] == address]
        fresh = (associated and isinstance(lease, dict) and lease.get("event") == "ACK" and
                 lease.get("epoch") == state["epoch"] and nonnegative(lease.get("sequence")) and
                 lease["sequence"] > state["sequence"] and lease.get("station") == state["station"] and
                 ipv4(address) and len(candidates) == 1)
        if fresh:
            verified = {"cidr": candidates[0], "sequence": lease["sequence"]}
            previous = state.get("verifiedLease")
            if previous is None or verified["sequence"] > previous["sequence"]:
                state["verifiedLease"] = verified
                self.journal.save(state)
            else:
                fresh = verified == previous
        if not fresh:
            self._remember_rollback_address(state, ids, status, link)
        return {"associated": associated, "ssid": state["ssid"], "dhcp": bool(fresh),
                "wpaState": status["wpa_state"],
                "ipv4": address if fresh else None}

    def remove(self, token):
        state = self._state(token)
        link = self.read_link()
        require(self.request("PING") == "PONG", "supplicant-unavailable")
        ids = profile_ids(self.request("LIST_NETWORKS"))
        if state["boot"] != link["boot"]:
            require(not ids, "boot-changed-with-profiles")
        else:
            require(state["station"] == link["station"], "wlan-identity-changed")
            owned = self._owned_id(state, ids)
            if owned is not None:
                require(state["profile"] in (None, owned), "ownership-conflict")
                if ids == [state["profile"]] and not state.get("verifiedLease") and not state.get("rollbackAddress"):
                    status = status_fields(self.request("STATUS"))
                    if self._associated(state, status):
                        self._remember_rollback_address(state, ids, status, self.read_link())
                self._ok("REMOVE_NETWORK " + owned)
        remaining = profile_ids(self.request("LIST_NETWORKS"))
        require(not remaining, "unexpected-profiles-preserved")
        after = self.read_link()
        pending = {"profileRemoved": True, "baselineRestored": False}
        if (after["boot"] != link["boot"] or after["station"] != link["station"] or
                not self._supplicant_idle()):
            return pending
        address_removed = False
        if after["addresses"]:
            verified = state.get("verifiedLease")
            cidr = verified["cidr"] if verified else state.get("rollbackAddress")
            if (not cidr or state["boot"] != after["boot"] or state["station"] != after["station"] or
                    after["addresses"] != [cidr]):
                return pending
            try:
                self.delete_address(cidr)
            except TrialError:
                # A failed reply can follow a completed deletion. Confirm by readback.
                pass
            else:
                address_removed = True
            final = self.read_link()
            require(not profile_ids(self.request("LIST_NETWORKS")), "unexpected-profiles-preserved")
            if (final["boot"] != after["boot"] or final["station"] != after["station"] or
                    final["addresses"] or not self._supplicant_idle()):
                return pending
        self.journal.complete({
            "boot": state["boot"],
            "epoch": state["epoch"],
            "addressObservedBeforeRemoval": bool(state.get("rollbackAddress") or state.get("verifiedLease")),
            "verifiedLeaseRecorded": bool(state.get("verifiedLease")),
            "trialAddressRemoved": address_removed,
        })
        result = {"profileRemoved": True, "baselineRestored": True}
        if address_removed:
            result["trialAddressRemoved"] = True
        return result

    def recover(self):
        state = self.journal.load()
        return self.remove(state["token"]) if state else {"pending": False}


def sync_dir(path):
    fd = os.open(path, os.O_RDONLY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


class Journal(object):
    def __init__(self, directory):
        self.directory = directory
        self.path = os.path.join(directory, "trial.json")
        self.receipt_path = os.path.join(directory, "last-rollback.json")

    def load(self):
        if not os.path.lexists(self.path):
            return None
        info = os.lstat(self.path)
        require(stat.S_ISREG(info.st_mode) and info.st_uid == 0 and info.st_mode & 0o077 == 0
                and info.st_size <= 2048, "unsafe-trial-state")
        with open(self.path, "rb") as stream:
            state = json.load(stream)
        require(isinstance(state, dict) and matches(TAG, state.get("token")) and
                (state.get("profile") is None or matches(ID, state["profile"])), "invalid-trial-state")
        verified = state.get("verifiedLease")
        require(verified is None or (isinstance(verified, dict) and wlan_cidr(verified.get("cidr")) and
                nonnegative(verified.get("sequence")) and nonnegative(state.get("sequence")) and
                verified["sequence"] > state["sequence"]), "invalid-verified-lease")
        rollback = state.get("rollbackAddress")
        require(rollback is None or (matches(ID, state.get("profile")) and wlan_cidr(rollback)),
                "invalid-rollback-address")
        return state

    def save(self, state):
        self._write(self.path, state)

    def _write(self, destination, data):
        fd, path = tempfile.mkstemp(dir=self.directory)
        try:
            with os.fdopen(fd, "wb") as stream:
                stream.write(json.dumps(data, sort_keys=True).encode("ascii"))
                stream.flush()
                os.fsync(stream.fileno())
            os.rename(path, destination)
            sync_dir(self.directory)
        finally:
            if os.path.exists(path):
                os.unlink(path)

    def complete(self, receipt):
        self._write(self.receipt_path, receipt)
        os.unlink(self.path)
        sync_dir(self.directory)


def local_supplicant(command):
    info = os.lstat(CONTROL)
    require(stat.S_ISSOCK(info.st_mode) and info.st_uid == 0, "unexpected-supplicant-socket")
    directory = tempfile.mkdtemp(dir=STATE_DIR)
    client = os.path.join(directory, "socket")
    sock = socket.socket(socket.AF_UNIX, socket.SOCK_DGRAM)
    try:
        sock.settimeout(2.0)
        sock.bind(client)
        sock.connect(CONTROL)
        sock.send(command.encode("ascii"))
        reply = sock.recv(65536)
        require(len(reply) < 65536, "supplicant-reply-too-large")
        return reply.decode("utf-8", "replace").rstrip("\r\n")
    except (OSError, socket.error):
        raise TrialError("supplicant-exchange-unconfirmed")
    finally:
        sock.close()
        if os.path.lexists(client):
            os.unlink(client)
        os.rmdir(directory)


def wlan_ip(action, cidr=None):
    command = ["/sbin/ip", "-4", "addr", action]
    if cidr is not None:
        command.append(cidr)
    command.extend(["dev", "wlan0"])
    proc = subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.PIPE)

    def stop():
        try:
            proc.kill()
        except OSError:
            pass

    timer = threading.Timer(2.0, stop)
    timer.start()
    try:
        output, _ = proc.communicate()
    finally:
        timer.cancel()
    require(proc.returncode == 0 and len(output) <= 65536, "wlan-address-operation-unconfirmed")
    return output.decode("ascii")


def wlan_link():
    with open("/proc/sys/kernel/random/boot_id") as stream:
        boot = stream.read().strip()
    with open("/sys/class/net/wlan0/address") as stream:
        station = stream.read().strip()
    require(matches(MAC, station), "wlan-station-unavailable")
    return {"boot": boot, "station": station, "addresses": global_wlan_addresses(wlan_ip("show"))}


def delete_wlan_address(cidr):
    require(wlan_cidr(cidr), "invalid-wlan-address")
    require(global_wlan_addresses(wlan_ip("show")) == [cidr], "wlan-address-set-changed")
    wlan_ip("del", cidr)


def main():
    import fcntl
    require(len(sys.argv) == 2 and sys.argv[1] in
            ("preflight", "scan", "begin", "status", "remove", "recover"), "unknown-action")
    require(os.geteuid() == 0, "study-root-required")
    with open("/var/jibo/mode.json", "rb") as stream:
        require(hashlib.sha256(stream.read(65537)).hexdigest() == MODE_HASH, "unexpected-study-mode")
    os.umask(0o077)
    if not os.path.lexists(STATE_DIR):
        os.mkdir(STATE_DIR, 0o700)
    info = os.lstat(STATE_DIR)
    require(stat.S_ISDIR(info.st_mode) and info.st_uid == 0 and info.st_mode & 0o077 == 0, "unsafe-state-directory")
    lock = os.open(os.path.join(STATE_DIR, "lock"), os.O_CREAT | os.O_RDWR | os.O_NOFOLLOW, 0o600)
    try:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except IOError:
            raise TrialError("trial-busy")
        trial = WifiTrial(local_supplicant, wlan_link, Journal(STATE_DIR), delete_wlan_address)
        action = sys.argv[1]
        if action in ("begin", "status", "remove"):
            raw = sys.stdin.read(8193)
            require(len(raw) <= 8192, "request-too-large")
            payload = json.loads(raw)
            require(isinstance(payload, dict), "invalid-request")
            del raw
        if action == "begin":
            result = trial.begin(payload["ssid"], payload.pop("passphrase"), payload["routerCursor"],
                                 payload.get("expectedBoot"))
        elif action == "status":
            result = trial.status(payload["trial"], payload.get("lease"))
        elif action == "remove":
            result = trial.remove(payload["trial"])
        elif action == "preflight":
            result = trial.preflight()
        elif action == "scan":
            result = trial.scan()
        else:
            result = trial.recover()
        print(json.dumps(result, sort_keys=True))
    finally:
        os.close(lock)


if __name__ == "__main__":
    try:
        main()
    except TrialError as error:
        print(json.dumps({"error": str(error)}))
        sys.exit(1)
    except (EnvironmentError, ValueError, KeyError, TypeError):
        print('{"error":"local-trial-operation-failed"}')
        sys.exit(1)
