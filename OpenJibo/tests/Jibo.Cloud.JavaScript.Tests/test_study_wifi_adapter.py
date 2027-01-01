import contextlib
import copy
import hashlib
from pathlib import Path
import socket
import stat
import sys
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "robot" / "skills" / "openjibo-welcome"))
import study_wifi_adapter as wifi


class Fixture:
    def __init__(self):
        self.saved = None
        self.receipt = None
        self.commands = []
        self.profiles = {}
        self.current = None
        self.supplicant_address = None
        self.addresses = []
        self.deleted_addresses = []
        self.address_delete_fails = False
        self.boot = "first"
        self.station = "02:00:00:00:00:01"
        self.fail = None
        self.sequence = 20
        self.trial = wifi.WifiTrial(self.request, self.link, self, self.delete_address)

    def link(self):
        return {"boot": self.boot, "station": self.station, "addresses": list(self.addresses)}

    def load(self):
        return copy.deepcopy(self.saved)

    def save(self, state):
        self.saved = copy.deepcopy(state)

    def complete(self, receipt):
        self.receipt = copy.deepcopy(receipt)
        self.saved = None

    def delete_address(self, cidr):
        self.deleted_addresses.append(cidr)
        if self.address_delete_fails:
            raise wifi.TrialError("wlan-address-operation-unconfirmed")
        self.addresses.remove(cidr)

    def request(self, command):
        fields = command.split(" ", 3)
        action = fields[0]
        self.commands.append(" ".join(fields[:3]) if fields[2:3] == ["psk"] else command)
        if self.fail and command.startswith(self.fail):
            self.fail = None
            return "FAIL"
        if action == "PING":
            return "PONG"
        if action == "LIST_NETWORKS":
            return "\n".join(["network id / ssid / bssid / flags"]
                             + [ident + "\tsynthetic\tany\t" for ident in sorted(self.profiles)])
        if action == "STATUS":
            if self.current is None:
                return "wpa_state=SCANNING"
            result = "wpa_state=COMPLETED\nid=" + self.current + "\nssid=Study Test"
            return result if self.supplicant_address is None else result + "\nip_address=" + self.supplicant_address
        if action == "SCAN_RESULTS":
            return ("bssid / frequency / signal level / flags / ssid\n"
                    "02:00:00:00:00:02\t2437\t-40\t[WPA2-PSK-CCMP][ESS]\tStudy Test\n"
                    "02:00:00:00:00:03\t2412\t-70\t[ESS]\tOpen Guest\n"
                    "02:00:00:00:00:04\t2412\t-70\t[WPA2-EAP-CCMP][ESS]\tEnterprise")
        if action == "ADD_NETWORK":
            self.profiles["0"] = {}
            return "0"
        ident = fields[1]
        if action == "GET_NETWORK":
            return self.profiles[ident].get(fields[2], "FAIL")
        if action == "SET_NETWORK":
            self.profiles[ident][fields[2]] = fields[3]
        elif action == "ENABLE_NETWORK":
            pass
        elif action == "REMOVE_NETWORK":
            del self.profiles[ident]
            if self.current == ident:
                self.current = None
        else:
            raise AssertionError("Unexpected command")
        return "OK"

    def begin(self):
        return self.trial.begin("Study Test", "example-pass", {"epoch": "router-run-1", "sequence": self.sequence})

    def lease(self, **changes):
        result = {"epoch": "router-run-1", "sequence": self.sequence + 1, "event": "ACK",
                  "station": self.station, "address": "192.0.2.42"}
        result.update(changes)
        return result


class WifiTrialTest(unittest.TestCase):
    def test_scan_uses_cached_compatible_networks_and_preserves_profiles(self):
        f = Fixture()
        self.assertEqual(f.trial.scan(), {"networks": ["Study Test"]})
        self.assertIn("SCAN_RESULTS", f.commands)
        self.assertNotIn("SCAN", f.commands)
        f.profiles["7"] = {}
        with self.assertRaisesRegex(wifi.TrialError, "profiles-already-present"):
            f.trial.scan()
        self.assertEqual(list(f.profiles), ["7"])

    def test_join_requires_association_and_matching_fresh_router_ack(self):
        f = Fixture()
        token = f.begin()["trial"]
        self.assertEqual(f.trial.status(token)["associated"], False)
        f.current = "0"
        f.addresses = ["192.0.2.42/24"]
        self.assertEqual(f.trial.status(token),
                         {"ssid": "Study Test", "associated": True, "dhcp": False, "ipv4": None,
                          "wpaState": "COMPLETED"})
        for evidence in (
            {"sequence": 20}, {"epoch": "previous-router-run"}, {"event": "RENEW"},
            {"sequence": True}, {"station": "02:00:00:00:00:09"}, {"address": "192.0.2.43"},
            {"address": "169.254.1.2"},
        ):
            self.assertFalse(f.trial.status(token, f.lease(**evidence))["dhcp"])
        self.assertEqual(f.trial.status(token, f.lease())["ipv4"], "192.0.2.42")
        self.assertEqual(f.saved["verifiedLease"], {"cidr": "192.0.2.42/24", "sequence": 21})
        self.assertEqual(f.profiles["0"]["psk"], hashlib.pbkdf2_hmac(
            "sha1", b"example-pass", b"Study Test", 4096, 32).hex())
        self.assertNotIn("example-pass", str(f.saved))
        self.assertNotIn(f.profiles["0"]["psk"], str(f.saved))
        self.assertFalse(any(command.startswith(("SAVE_CONFIG", "SELECT_NETWORK")) for command in f.commands))

    def test_rollback_keeps_receipt_while_a_wlan_address_remains(self):
        f = Fixture()
        token = f.begin()["trial"]
        f.addresses = ["192.0.2.42/24"]
        self.assertEqual(f.trial.remove(token), {"profileRemoved": True, "baselineRestored": False})
        self.assertIsNotNone(f.saved)
        f.addresses = []
        self.assertEqual(f.trial.recover(), {"profileRemoved": True, "baselineRestored": True})
        self.assertIsNone(f.saved)
        self.assertEqual(f.commands.count("REMOVE_NETWORK 0"), 1)
        self.assertEqual(f.deleted_addresses, [])

    def test_cancel_captures_the_address_before_removal_without_an_ack_or_status_poll(self):
        f = Fixture()
        token = f.begin()["trial"]
        f.current = "0"
        f.supplicant_address = "192.0.2.42"
        f.addresses = ["192.0.2.42/24"]
        before_remove = []
        request = f.trial.request

        def observe(command):
            if command.startswith("REMOVE_NETWORK"):
                before_remove.append(f.load())
            return request(command)

        f.trial.request = observe
        self.assertEqual(f.trial.remove(token), {
            "profileRemoved": True, "baselineRestored": True, "trialAddressRemoved": True,
        })
        self.assertEqual(before_remove[0]["rollbackAddress"], "192.0.2.42/24")
        self.assertNotIn("verifiedLease", before_remove[0])
        self.assertEqual(f.deleted_addresses, ["192.0.2.42/24"])
        self.assertEqual(f.receipt, {
            "boot": f.boot, "epoch": "router-run-1", "addressObservedBeforeRemoval": True,
            "verifiedLeaseRecorded": False, "trialAddressRemoved": True,
        })

    def test_status_saves_cleanup_evidence_without_verifying_dhcp(self):
        f = Fixture()
        token = f.begin()["trial"]
        f.current = "0"
        f.addresses = ["192.0.2.42/24"]
        self.assertFalse(f.trial.status(token)["dhcp"])
        self.assertEqual(f.saved["rollbackAddress"], "192.0.2.42/24")
        self.assertNotIn("verifiedLease", f.saved)
        f.current = None
        f.profiles.clear()
        self.assertTrue(f.trial.recover()["baselineRestored"])
        self.assertEqual(f.deleted_addresses, ["192.0.2.42/24"])

    def test_cancel_preserves_unattributed_changed_and_extra_addresses(self):
        for before, after, reported in (
            (["192.0.2.42/24"], ["192.0.2.42/24"], "192.0.2.99"),
            (["192.0.2.42/24"], ["192.0.2.42/25"], None),
            (["192.0.2.42/24"], ["192.0.2.99/24"], None),
            (["192.0.2.42/24"], ["192.0.2.42/24", "192.0.2.99/24"], None),
        ):
            f = Fixture()
            token = f.begin()["trial"]
            f.current = "0"
            f.supplicant_address = reported
            f.addresses = before[:]
            self.assertFalse(f.trial.status(token)["dhcp"])
            f.current = None
            f.addresses = after[:]
            self.assertFalse(f.trial.remove(token)["baselineRestored"])
            self.assertEqual(f.deleted_addresses, [])
            self.assertEqual(f.addresses, after)
            self.assertIsNone(f.receipt)

    def test_rollback_clears_only_the_verified_lingering_cidr(self):
        f = Fixture()
        token = f.begin()["trial"]
        f.current = "0"
        f.addresses = ["192.0.2.42/24"]
        self.assertTrue(f.trial.status(token, f.lease())["dhcp"])
        self.assertEqual(f.trial.remove(token), {
            "profileRemoved": True, "baselineRestored": True, "trialAddressRemoved": True,
        })
        self.assertEqual(f.deleted_addresses, ["192.0.2.42/24"])
        self.assertEqual(f.addresses, [])
        self.assertIsNone(f.saved)

    def test_rollback_preserves_changed_or_additional_addresses(self):
        for addresses in (["192.0.2.42/25"], ["192.0.2.99/24"],
                          ["192.0.2.42/24", "192.0.2.99/24"]):
            f = Fixture()
            token = f.begin()["trial"]
            f.current = "0"
            f.addresses = ["192.0.2.42/24"]
            self.assertTrue(f.trial.status(token, f.lease())["dhcp"])
            f.addresses = addresses[:]
            self.assertFalse(f.trial.remove(token)["baselineRestored"])
            self.assertEqual(f.deleted_addresses, [])
            self.assertEqual(f.addresses, addresses)
            self.assertIsNotNone(f.saved)

    def test_failed_exact_delete_retains_the_record_for_retry(self):
        f = Fixture()
        token = f.begin()["trial"]
        f.current = "0"
        f.addresses = ["192.0.2.42/24"]
        self.assertTrue(f.trial.status(token, f.lease())["dhcp"])
        f.address_delete_fails = True
        self.assertFalse(f.trial.remove(token)["baselineRestored"])
        self.assertIsNotNone(f.saved)
        f.address_delete_fails = False
        self.assertTrue(f.trial.recover()["baselineRestored"])
        self.assertEqual(f.commands.count("REMOVE_NETWORK 0"), 1)

    def test_old_ack_cannot_rebind_the_verified_prefix(self):
        f = Fixture()
        token = f.begin()["trial"]
        f.current = "0"
        f.addresses = ["192.0.2.42/24"]
        self.assertTrue(f.trial.status(token, f.lease())["dhcp"])
        f.addresses = ["192.0.2.42/25"]
        self.assertFalse(f.trial.status(token, f.lease())["dhcp"])
        self.assertEqual(f.saved["verifiedLease"]["cidr"], "192.0.2.42/24")

    def test_address_from_a_previous_boot_is_preserved(self):
        f = Fixture()
        token = f.begin()["trial"]
        f.current = "0"
        f.addresses = ["192.0.2.42/24"]
        self.assertTrue(f.trial.status(token, f.lease())["dhcp"])
        f.boot = "second"
        f.profiles.clear()
        f.current = None
        self.assertFalse(f.trial.recover()["baselineRestored"])
        self.assertEqual(f.deleted_addresses, [])

    def test_wlan_ip_reads_the_exact_prefix_and_rejects_non_cidr_input(self):
        output = ("    inet 192.0.2.42/24 brd 192.0.2.255 scope global wlan0\n"
                  "    inet 169.254.0.2/16 scope global wlan0\n"
                  "    inet 127.0.0.1/8 scope host wlan0\n")
        self.assertEqual(wifi.global_wlan_addresses(output), ["192.0.2.42/24"])
        read = SimpleNamespace(returncode=0, communicate=lambda: (output.encode(), b""))
        delete = SimpleNamespace(returncode=0, communicate=lambda: (b"", b""))
        with patch.object(wifi.subprocess, "Popen", side_effect=[read, delete, read]) as popen:
            wifi.delete_wlan_address("192.0.2.42/24")
            self.assertEqual([call.args[0] for call in popen.call_args_list], [
                ["/sbin/ip", "-4", "addr", "show", "dev", "wlan0"],
                ["/sbin/ip", "-4", "addr", "del", "192.0.2.42/24", "dev", "wlan0"],
            ])
            with self.assertRaisesRegex(wifi.TrialError, "invalid-wlan-address"):
                wifi.delete_wlan_address("192.0.2.42/33")
            with self.assertRaisesRegex(wifi.TrialError, "wlan-address-set-changed"):
                wifi.delete_wlan_address("192.0.2.42/25")
            self.assertEqual(popen.call_count, 3)

    def test_already_configured_or_addressed_wlan_refuses_to_add(self):
        for field, value, reason in (
            ("profiles", {"0": {}}, "profiles-already-present"),
            ("addresses", ["192.0.2.42/24"], "wlan-baseline-not-idle"),
        ):
            f = Fixture()
            setattr(f, field, value)
            with self.assertRaisesRegex(wifi.TrialError, reason):
                f.begin()
            self.assertNotIn("ADD_NETWORK", f.commands)
            self.assertIsNone(f.saved)

    def test_failure_after_tagging_removes_owned_profile(self):
        f = Fixture()
        f.fail = "SET_NETWORK 0 psk "
        with self.assertRaisesRegex(wifi.TrialError, "supplicant-command-refused"):
            f.begin()
        self.assertEqual(f.profiles, {})
        self.assertIsNone(f.saved)
        self.assertIn("REMOVE_NETWORK 0", f.commands)

    def test_interruption_before_tagging_preserves_unknown_profile(self):
        f = Fixture()
        f.fail = "SET_NETWORK 0 id_str "
        with self.assertRaisesRegex(wifi.TrialError, "join-failed-recovery-pending"):
            f.begin()
        self.assertEqual(list(f.profiles), ["0"])
        self.assertIsNotNone(f.saved)
        self.assertNotIn("REMOVE_NETWORK 0", f.commands)

    def test_interruption_after_tagging_recovers_even_before_numeric_id_is_saved(self):
        f = Fixture()
        f.begin()
        f.saved["profile"] = None
        self.assertTrue(f.trial.recover()["baselineRestored"])
        self.assertNotIn("0", f.profiles)

    def test_recycled_or_foreign_ids_are_never_deleted(self):
        f = Fixture()
        f.begin()
        f.profiles["0"]["id_str"] = '"someone-elses-profile"'
        with self.assertRaisesRegex(wifi.TrialError, "unexpected-profiles-preserved"):
            f.trial.recover()
        self.assertNotIn("REMOVE_NETWORK 0", f.commands)
        self.assertIsNotNone(f.saved)

    def test_cleanup_removes_only_own_profile_if_another_appears(self):
        f = Fixture()
        f.begin()
        f.profiles["7"] = {}
        with self.assertRaisesRegex(wifi.TrialError, "unexpected-profiles-preserved"):
            f.trial.recover()
        self.assertEqual(list(f.profiles), ["7"])
        self.assertIn("REMOVE_NETWORK 0", f.commands)
        self.assertNotIn("REMOVE_NETWORK 7", f.commands)

    def test_reboot_never_deletes_a_profile_from_a_different_boot(self):
        f = Fixture()
        f.begin()
        f.boot = "second"
        with self.assertRaisesRegex(wifi.TrialError, "boot-changed-with-profiles"):
            f.trial.recover()
        self.assertNotIn("REMOVE_NETWORK 0", f.commands)
        f.profiles = {}
        self.assertTrue(f.trial.recover()["baselineRestored"])

    def test_transport_sends_over_local_datagram_and_cleans_up_after_timeout(self):
        class Datagram:
            def settimeout(self, seconds):
                self.seconds = seconds

            def bind(self, path):
                self.path = Path(path)
                self.path.touch()

            def connect(self, path):
                self.target = path

            def send(self, command):
                self.command = command

            def recv(self, size):
                if should_timeout:
                    raise socket.timeout()
                return b"PONG\n"

            def close(self):
                self.closed = True

        for should_timeout in (False, True):
            with tempfile.TemporaryDirectory() as scratch:
                datagram = Datagram()
                unix_family = getattr(socket, "AF_UNIX", 1)
                original_stat = wifi.os.lstat

                def lstat(path):
                    if path == wifi.CONTROL:
                        return SimpleNamespace(st_mode=stat.S_IFSOCK, st_uid=0)
                    return original_stat(path)

                expectation = (self.assertRaisesRegex(wifi.TrialError, "supplicant-exchange-unconfirmed")
                               if should_timeout else contextlib.nullcontext())
                with patch.object(wifi, "STATE_DIR", scratch), patch.object(wifi.os, "lstat", lstat), \
                        patch.object(wifi.socket, "AF_UNIX", unix_family, create=True), \
                        patch.object(wifi.socket, "socket", return_value=datagram) as factory, expectation:
                    self.assertEqual(wifi.local_supplicant("PING"), "PONG")
                factory.assert_called_once_with(unix_family, socket.SOCK_DGRAM)
                self.assertEqual((datagram.target, datagram.command, datagram.seconds),
                                 ("/run/wpa_supplicant/wlan0", b"PING", 2.0))
                self.assertTrue(datagram.closed)
                self.assertEqual(list(Path(scratch).iterdir()), [])


if __name__ == "__main__":
    unittest.main()
