"""Staging tests use the exact signed ZIP fixtures and a synthetic backup."""
import hashlib
import importlib.util
import json
from pathlib import Path
import shutil
import tempfile
import unittest
from unittest.mock import MagicMock, patch
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[1]
PATH = ROOT / "scripts/cloud/stage-published-portable-upgrade.py"
SPEC = importlib.util.spec_from_file_location("portable_upgrade", PATH)
upgrade = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(upgrade)
SOURCE_ENV = b"OPENJIBO_USER_ENCRYPT=synthetic-keep-private\r\n"
POSTGRES = "postgres:16-alpine"
POSTGRES_ID = "sha256:" + "c" * 64


class PortableUpgradeStagingTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        self.source, self.target, self.backup, self.output = (
            root / name for name in ("source", "candidate", "backup", "stage"))
        for directory, release in ((self.source, "runtime-preview-41757874916"),
                                   (self.target, "runtime-preview-41768412801")):
            bundle = ROOT / "tests/fixtures/published-starters" / release / "starter-portable-preview.zip"
            with ZipFile(bundle) as archive:
                archive.extractall(directory)
        self.env = self.source / ".env"
        self.env.write_bytes(SOURCE_ENV)
        (self.source / ".preview-launch.lock").write_text("Original launch")
        self.override = upgrade.launcher.preview_override(8099).encode()
        (self.source / upgrade.OVERRIDE).write_bytes(self.override)
        self.containers = {}
        for role, reference, mount in (("api", upgrade.launcher.PORTAL_IMAGE, "/data"),
                                        ("migrate", upgrade.launcher.PORTAL_IMAGE, "/data"),
                                        ("postgres", POSTGRES, "/var/lib/postgresql/data")):
            self.containers[role] = {
                "Id": {"api": "a", "migrate": "b", "postgres": "c"}[role] * 64,
                "Image": reference.split("@")[1] if "@" in reference else POSTGRES_ID,
                "Config": {"Image": reference, "Env": ["OpenJibo__UserIntegrations__PersistencePath=/data/user-integrations.json"]},
                "Mounts": [{"Type": "volume", "Destination": mount, "Name": "test-data" if mount == "/data" else "test-postgres"}],
                "RestartCount": 0, "State": {"Running": role == "postgres"},
            }
        records = {role: {"imageId": entry["Image"], "imageReference": entry["Config"]["Image"],
                           "environment": entry["Config"]["Env"]} for role, entry in self.containers.items()}
        self.backup.mkdir()
        (self.backup / "configuration.env").write_bytes(SOURCE_ENV)
        runtime = {"schema": upgrade.backup.SCHEMA, "containers": records,
                   "composeInputs": upgrade.backup.compose_inputs([self.source / upgrade.COMPOSE,
                                                                    self.source / upgrade.OVERRIDE])}
        (self.backup / upgrade.backup.RUNTIME_FILE).write_text(json.dumps(runtime), encoding="utf-8")
        for name in ("state.dump", "memory.dump", "api-data.tar"):
            (self.backup / name).write_bytes(b"synthetic fixture content")
        manifest = {"schema": upgrade.backup.SCHEMA, "applicationWritersObservedStopped": True,
                    "externalWritersStoppedAcknowledged": True,
                    "files": {name: upgrade.backup.file_record(self.backup / name) for name in upgrade.backup.FILES}}
        (self.backup / "manifest.json").write_text(json.dumps(manifest), encoding="utf-8")
        self.args = MagicMock(
            source=self.source, candidate=self.target, backup=self.backup, output=self.output,
            expected_manifest_sha256=hashlib.sha256((self.backup / "manifest.json").read_bytes()).hexdigest(),
            project="openjibo-fixture", port=8099, sudo_docker=False,
        )

    def test_stages_private_environment_and_carries_default_volume_identity(self):
        with patch.object(upgrade.platform, "system", return_value="Linux"), \
             patch.object(upgrade.platform, "machine", return_value="x86_64"), \
             patch.object(upgrade.launcher, "local_docker_endpoint", return_value="unix:///var/run/docker.sock"), \
             patch.object(upgrade.launcher, "run", return_value="linux/x86_64/Docker Engine"), \
             patch.object(upgrade.backup, "observe", return_value=self.containers), \
             patch.object(upgrade.launcher, "preview_containers", return_value={
                 name: MagicMock(id=container["Id"]) for name, container in self.containers.items()}), \
             patch.object(upgrade.migration, "image_id", side_effect=lambda ref, _: ref.split("@")[-1]
                          if ref != POSTGRES else POSTGRES_ID), \
             patch.object(upgrade.migration, "copy_scripts", side_effect=[{"old.sql": b"SQL"},
                                                                         {"old.sql": b"SQL", "new.sql": b"MORE"}]):
            summary = upgrade.stage(self.args)
        plan = json.loads((self.output / "upgrade-plan.json").read_text(encoding="utf-8"))
        self.assertTrue(summary["staged"])
        self.assertFalse(summary["servicesStarted"])
        self.assertEqual(summary["addedMigrations"], ["new.sql"])
        self.assertEqual(plan["volumes"], {"api": "test-data", "postgres": "test-postgres"})
        self.assertEqual(plan["project"], self.args.project)
        self.assertEqual((self.output / ".env").read_bytes(), SOURCE_ENV)
        self.assertEqual((self.output / upgrade.OVERRIDE).read_bytes(), self.override)
        self.assertEqual((self.output / upgrade.COMPOSE).read_bytes(), (self.target / upgrade.COMPOSE).read_bytes())
        self.assertIn(str(self.output.resolve() / upgrade.COMPOSE), plan["composeCommand"])
        self.assertEqual(self.env.read_bytes(), SOURCE_ENV)
        self.assertFalse((self.target / ".env").exists())
        self.assertNotIn("synthetic-keep-private", json.dumps(plan))

    def test_refuses_a_changed_environment_before_contacting_docker(self):
        self.env.write_bytes(b"modified")
        with patch.object(upgrade.launcher, "local_docker_endpoint") as daemon:
            with self.assertRaisesRegex(ValueError, "captured in the verified backup"):
                upgrade.stage(self.args)
        daemon.assert_not_called()
        self.assertFalse(self.output.exists())

    def test_legacy_file_absence_requires_the_exact_daemon_response(self):
        api = {"Id": "a" * 64, "Config": {"Env": []}}
        absent = (f"Error response from daemon: Could not find the file {upgrade.LEGACY_FILE} "
                  f"in container {api['Id']}\n").encode()
        for code, message, expected in ((1, absent, True), (1, b"daemon unavailable", False),
                                        (0, b"", False)):
            with self.subTest(code=code, message=message), patch.object(
                    upgrade.subprocess, "run", return_value=MagicMock(returncode=code, stderr=message)):
                if expected:
                    self.assertEqual(upgrade.check_integration_state(["docker"], {}, api),
                                     "legacy-default-file-absent")
                else:
                    with self.assertRaisesRegex(ValueError, "legacy integration file"):
                        upgrade.check_integration_state(["docker"], {}, api)

    def prepare_apply_fixture(self):
        shutil.copytree(self.target, self.output)
        (self.output / ".env").write_bytes(SOURCE_ENV)
        (self.output / upgrade.OVERRIDE).write_bytes(self.override)
        plan = {"schema": "openjibo.portable-preview-upgrade-stage.v2", "composeCommand": ["docker", "compose"],
                "project": self.args.project, "sourceVersion": "old", "candidateVersion": "new",
                "candidateImage": upgrade.launcher.PRIVACY_IMAGE,
                "backupManifestSha256": self.args.expected_manifest_sha256,
                "sourceCheckpoint": {"api": {"restartCount": 0}}}
        (self.output / upgrade.PLAN).write_text(json.dumps(plan), encoding="utf-8")
        return plan

    def test_apply_starts_only_after_review_and_records_success(self):
        plan = self.prepare_apply_fixture()
        with patch.object(upgrade, "review", return_value=(plan, SOURCE_ENV, self.override, ["docker"], {})), \
             patch.object(upgrade.launcher, "run") as command, patch.object(upgrade.launcher, "wait_health") as health, \
             patch.object(upgrade, "verify_applied") as verify:
            receipt = upgrade.apply_staged(self.args)
            self.assertTrue(receipt["originalVolumesVerified"])
            self.assertEqual(json.loads((self.output / upgrade.RESULT).read_text()), receipt)
            self.assertEqual(command.call_count, 2)
            self.assertEqual(command.call_args_list[0].args[0], ["docker", "compose", "--profile", "self-hosted", "config", "--quiet"])
            self.assertEqual(command.call_args_list[1].args[0], ["docker", "compose", "up", "-d", "--no-build",
                                                               "--pull", "never", "postgres", "migrate", "api"])
            health.assert_called_once_with(8099)
            verify.assert_called_once()
            with self.assertRaisesRegex(ValueError, "already attempted"):
                upgrade.apply_staged(self.args)
            self.assertEqual(command.call_count, 2)

    def test_apply_refuses_changed_source_or_stage_without_an_attempt(self):
        plan = self.prepare_apply_fixture()
        changed = dict(plan, sourceCheckpoint={"api": {"restartCount": 1}})
        with patch.object(upgrade, "review", return_value=(changed, SOURCE_ENV, self.override, ["docker"], {})), \
             patch.object(upgrade.launcher, "run") as command:
            with self.assertRaisesRegex(ValueError, "original services changed"):
                upgrade.apply_staged(self.args)
            command.assert_not_called()
        (self.output / ".env").write_bytes(b"unexpected")
        with patch.object(upgrade, "review", return_value=(plan, SOURCE_ENV, self.override, ["docker"], {})), \
             patch.object(upgrade.launcher, "run") as command:
            with self.assertRaisesRegex(ValueError, "staged files no longer match"):
                upgrade.apply_staged(self.args)
            command.assert_not_called()
        self.assertFalse((self.output / upgrade.ATTEMPT).exists())

    def test_failed_compose_apply_retains_attempt_without_success(self):
        plan = self.prepare_apply_fixture()
        with patch.object(upgrade, "review", return_value=(plan, SOURCE_ENV, self.override, ["docker"], {})), \
             patch.object(upgrade.launcher, "run", side_effect=["", ValueError("synthetic apply failure")]), \
             patch.object(upgrade.launcher, "wait_health") as health:
            with self.assertRaisesRegex(ValueError, "synthetic apply failure"):
                upgrade.apply_staged(self.args)
            health.assert_not_called()
        self.assertTrue((self.output / upgrade.ATTEMPT).is_file())
        self.assertFalse((self.output / upgrade.RESULT).exists())


if __name__ == "__main__":
    unittest.main()
