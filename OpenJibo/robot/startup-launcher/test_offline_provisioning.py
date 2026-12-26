"""Synthetic tests. Run with python3 -B -m unittest -v in the extracted ZIP."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

import offline_provisioning as provision


class OfflineProvisioningTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.parent = Path(scratch.name).resolve()
        self.root = self.parent / "copy"
        self.root.mkdir(mode=0o700)
        self.state = self.parent / "private"
        self.state.mkdir(mode=0o700)
        self.plan = self.parent / "issued.json"
        self.issued = {
            "credentials": {"accessKeyId": "fixture-id", "secretAccessKey": "fixture-secret-synthetic",
                            "region": "lab"},
            "apiHost": "api.study.home.arpa", "apiPort": 443,
            "hubHost": "hub.study.home.arpa", "hubPort": 9443,
            "socketSuffix": "-socket.study.home.arpa", "mode": "normal",
        }
        self.plan.touch(mode=0o600)
        self.plan.write_text(json.dumps(self.issued))
        fixtures = {
            provision.JETSTREAM: {"HubClient": {"region-settings": {"api": {"stock": True}},
                                                "override": {"unrelated": "keep"}}},
            provision.SERVER: {"NotificationSubsystem": {"serverURLSuffix": "-stock.example.test"}},
            provision.MODE: {"mode": "int-developer", "keep": True},
        }
        for name, value in fixtures.items():
            path = self.root / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(json.dumps(value).encode() + b"\r\n")
            path.chmod(0o640)

    def run_trial(self, action, root=None):
        return provision.transact(action, root or self.root, self.state,
                                  self.plan if action == "prepare" else None)

    def read_json(self, name):
        return json.loads((self.root / name).read_bytes())

    def test_fresh_oobe_restores_missing_credentials(self):
        baseline = provision.observe(self.root)
        self.assertEqual(self.run_trial("prepare"), {"prepared": True})
        self.assertEqual(provision.observe(self.root), baseline)
        self.assertTrue(self.run_trial("status")["baselineRestored"])
        self.assertTrue(self.run_trial("apply")["candidateInstalled"])
        self.assertEqual(self.read_json(provision.CREDENTIALS), self.issued["credentials"])
        self.assertEqual((self.root / provision.CREDENTIALS).stat().st_mode & 0o777, 0o600)
        hub = self.read_json(provision.JETSTREAM)["HubClient"]
        self.assertEqual(hub["region-settings"]["api"], {"stock": True})
        self.assertEqual(hub["region-settings"]["lab"]["hub_port"], 9443)
        self.assertEqual(hub["override"]["entrypoint_hostname"], "api.study.home.arpa")
        self.assertTrue(hub["override"]["hub_secure"])
        self.assertEqual(hub["override"]["unrelated"], "keep")
        self.assertEqual(self.read_json(provision.MODE), {"mode": "normal", "keep": True})
        self.assertEqual(self.read_json(provision.SERVER)["NotificationSubsystem"]["serverURLSuffix"],
                         "-socket.study.home.arpa")
        self.assertTrue(self.run_trial("apply")["candidateInstalled"])
        self.assertTrue(self.run_trial("rollback")["baselineRestored"])
        self.assertTrue(self.run_trial("rollback")["baselineRestored"])
        self.assertEqual(provision.observe(self.root), baseline)
        with self.assertRaisesRegex(ValueError, "Rollback began"):
            self.run_trial("apply")

    def test_restores_original_credentials_even_if_empty(self):
        credential = self.root / provision.CREDENTIALS
        for original in (b"", b'{ "region": "api" }\r\n'):
            with self.subTest(original=original), tempfile.TemporaryDirectory(dir=self.parent) as state:
                self.state = Path(state)
                credential.write_bytes(original)
                credential.chmod(0o666)
                baseline = provision.observe(self.root)
                self.run_trial("prepare")
                self.run_trial("apply")
                self.run_trial("rollback")
                self.assertEqual(provision.observe(self.root), baseline)

    def test_interrupted_apply_and_rollback_resume(self):
        baseline = provision.observe(self.root)
        self.run_trial("prepare")
        replace = provision.replace

        def fail_at(name):
            def writer(path, record, stage):
                if path == self.root / name:
                    raise OSError("injected interruption")
                replace(path, record, stage)
            return writer

        with patch.object(provision, "replace", side_effect=fail_at(provision.MODE)):
            with self.assertRaises(OSError):
                self.run_trial("apply")
        status = self.run_trial("status")
        self.assertFalse(status["candidateInstalled"])
        self.assertFalse(status["baselineRestored"])
        self.assertFalse(status["unexpectedChanges"])
        self.assertTrue(self.run_trial("apply")["candidateInstalled"])
        with patch.object(provision, "replace", side_effect=fail_at(provision.SERVER)):
            with self.assertRaises(OSError):
                self.run_trial("rollback")
        self.assertTrue(self.run_trial("status")["rollbackStarted"])
        with self.assertRaises(ValueError):
            self.run_trial("apply")
        self.run_trial("rollback")
        self.assertEqual(provision.observe(self.root), baseline)

    def test_process_exit_with_staged_credentials_leaves_recoverable_trial(self):
        baseline = provision.observe(self.root)
        self.run_trial("prepare")
        other_state = self.parent / "other-private"
        other_state.mkdir(mode=0o700)
        provision.transact("prepare", self.root, other_state, self.plan)
        child = """
import os
from pathlib import Path
import sys
import offline_provisioning as provision

root, state = map(Path, sys.argv[1:])
replace = provision.os.replace
def terminate_before_publish(source, destination):
    if destination == root / provision.CREDENTIALS:
        os._exit(79)
    replace(source, destination)
provision.os.replace = terminate_before_publish
provision.transact("apply", root, state)
"""
        result = subprocess.run([sys.executable, "-B", "-c", child, str(self.root), str(self.state)],
                                cwd=Path(provision.__file__).parent)
        self.assertEqual(result.returncode, 79)
        status = self.run_trial("status")
        self.assertEqual(status["pendingStagedFiles"], 1)
        self.assertFalse(status["baselineRestored"])
        self.assertFalse(status["candidateInstalled"])
        fresh_state = self.parent / "fresh-private"
        fresh_state.mkdir(mode=0o700)
        interrupted = provision.observe(self.root)
        stage, = self.root.rglob("*.openjibo-*.tmp")
        staged_bytes = stage.read_bytes()
        with self.assertRaisesRegex(ValueError, "different journal"):
            provision.transact("prepare", self.root, fresh_state, self.plan)
        cli = subprocess.run(
            [sys.executable, "-B", provision.__file__, "prepare", "--root", str(self.root),
             "--state", str(fresh_state), "--input", str(self.plan)],
            capture_output=True, text=True, check=False,
        )
        self.assertEqual(cli.returncode, 1)
        self.assertIn("journal that owns the staged files", cli.stderr)
        self.assertNotIn(str(self.root), cli.stderr)
        self.assertFalse((fresh_state / "journal.json").exists())
        other_status = provision.transact("status", self.root, other_state)
        self.assertEqual(other_status["foreignStagedFiles"], 1)
        self.assertTrue(other_status["unexpectedChanges"])
        self.assertFalse(other_status["baselineRestored"])
        self.assertFalse(other_status["candidateInstalled"])
        for action in ("apply", "rollback"):
            with self.assertRaisesRegex(ValueError, "different journal"):
                provision.transact(action, self.root, other_state)
        self.assertEqual(stage.read_bytes(), staged_bytes)
        self.assertEqual(provision.observe(self.root), interrupted)
        self.assertTrue(self.run_trial("rollback")["baselineRestored"])
        self.assertEqual(self.run_trial("status")["pendingStagedFiles"], 0)
        self.assertFalse(list(self.root.rglob("*.openjibo-*.tmp")))
        self.assertEqual(provision.observe(self.root), baseline)
        self.assertEqual(provision.transact("prepare", self.root, fresh_state, self.plan), {"prepared": True})

    def test_drift_and_wrong_tree_refuse_before_writes(self):
        self.run_trial("prepare")
        other = self.parent / "other"
        shutil.copytree(self.root, other)
        with self.assertRaisesRegex(ValueError, "different copied tree"):
            self.run_trial("apply", other)
        (self.root / provision.MODE).write_text('{"mode":"oobe"}')
        self.assertTrue(self.run_trial("status")["unexpectedChanges"])
        changed = provision.observe(self.root)
        for action in ("apply", "rollback"):
            with self.assertRaisesRegex(ValueError, "Unexpected change"):
                self.run_trial(action)
            self.assertEqual(provision.observe(self.root), changed)

    def test_rejects_symlinks_and_hardlinks(self):
        candidate = self.root / provision.CREDENTIALS
        candidate.symlink_to(self.plan)
        with self.assertRaises(ValueError):
            self.run_trial("prepare")
        candidate.unlink()
        os.link(self.plan, candidate)
        with self.assertRaises(ValueError):
            self.run_trial("prepare")
        self.assertEqual(json.loads(self.plan.read_bytes()), self.issued)

    def test_cli_and_private_journal(self):
        script = Path(provision.__file__)
        command = [sys.executable, "-B", str(script)]
        args = ["--root", str(self.root), "--state", str(self.state)]
        for action in ("prepare", "apply", "status", "rollback"):
            inputs = ["--input", str(self.plan)] if action == "prepare" else []
            result = subprocess.run(command + [action, *args, *inputs], capture_output=True, check=True)
            self.assertNotIn(b"fixture-", result.stdout + result.stderr)
            self.assertIsInstance(json.loads(result.stdout), dict)
        journal = self.state / "journal.json"
        self.assertEqual(journal.stat().st_mode & 0o777, 0o600)
        damaged = json.loads(journal.read_bytes())
        damaged["sha256"] = "0" * 64
        journal.write_text(json.dumps(damaged))
        with self.assertRaisesRegex(ValueError, "digest mismatch"):
            self.run_trial("status")

    def test_missing_issued_fields_do_not_create_journal(self):
        del self.issued["credentials"]["secretAccessKey"]
        self.plan.write_text(json.dumps(self.issued))
        baseline = provision.observe(self.root)
        with self.assertRaises(ValueError):
            self.run_trial("prepare")
        self.assertEqual(provision.observe(self.root), baseline)
        self.assertFalse((self.state / "journal.json").exists())

    def test_missing_jetstream_requires_opt_in_and_rollback_restores_absence(self):
        jetstream = self.root / provision.JETSTREAM
        jetstream.unlink()
        baseline = provision.observe(self.root)
        with self.assertRaisesRegex(ValueError, "requires offline rehearsal opt-in"):
            self.run_trial("prepare")
        self.assertFalse((self.state / "journal.json").exists())
        self.issued[provision.MISSING_JETSTREAM] = True
        self.plan.write_text(json.dumps(self.issued))
        self.assertEqual(self.run_trial("prepare"), {"prepared": True, "syntheticJetstream": True})
        self.assertFalse(jetstream.exists())
        self.assertTrue(self.run_trial("apply")["candidateInstalled"])
        self.assertEqual(self.read_json(provision.JETSTREAM)["HubClient"]["override"]["entrypoint_hostname"],
                         self.issued["apiHost"])
        self.assertTrue(self.run_trial("rollback")["baselineRestored"])
        self.assertEqual(provision.observe(self.root), baseline)

    def test_missing_jetstream_opt_in_refuses_an_existing_config(self):
        self.issued[provision.MISSING_JETSTREAM] = True
        self.plan.write_text(json.dumps(self.issued))
        with self.assertRaisesRegex(ValueError, "already present"):
            self.run_trial("prepare")
        self.assertFalse((self.state / "journal.json").exists())
