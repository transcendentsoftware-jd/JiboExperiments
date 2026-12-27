"""Portable backup failures must not produce a completion manifest or leak secrets."""
import argparse
import copy
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import subprocess
import tempfile
import unittest
from unittest import mock

SCRIPT = Path(__file__).resolve().parents[1] / "scripts/cloud/backup-self-hosted.py"
spec = importlib.util.spec_from_file_location("backup", SCRIPT)
backup = importlib.util.module_from_spec(spec)
spec.loader.exec_module(backup)


def containers():
    shared = ["OPENJIBO_USER_ENCRYPT=private-encryption", "OPENJIBO_USER_SALT=private-salt",
              "OPENJIBO_POSTGRES_PASSWORD=private-password"]
    api = shared + ["OpenJibo__Deployment__Mode=self-hosted-isolated", "OpenJibo__State__Backend=PostgreSql",
                    "OpenJibo__PersonalMemory__Backend=PostgreSql", "OpenJibo__Media__Backend=File",
                    "OpenJibo__Media__DirectoryPath=/data/media", "OPENJIBO_POSTGRES_HOST=postgres",
                    "OPENJIBO_POSTGRES_PORT=5432", "OPENJIBO_POSTGRES_USER=openjibo"]
    result = {}
    for index, name in enumerate(("api", "migrate", "postgres"), 1):
        pg = name == "postgres"
        result[name] = {
            "Id": str(index) * 64, "Image": "sha256:" + str(index) * 64, "RestartCount": 0,
            "Config": {"Image": "test/image", "Env": (["POSTGRES_USER=openjibo", "POSTGRES_DB=openjibo_state"]
                                                      if pg else api if name == "api" else shared),
                       "Labels": {"com.docker.compose.project": "test", "com.docker.compose.service": name,
                                  "com.docker.compose.oneoff": "False"}},
            "Mounts": [{"Type": "volume", "Name": "pg-data" if pg else "api-data",
                        "Destination": "/var/lib/postgresql/data" if pg else "/data"}],
            "State": {"Running": pg, "Status": "running" if pg else "exited", "Paused": False,
                      "Restarting": False, "StartedAt": "start", "FinishedAt": "finish"},
        }
    result["postgres"]["Mounts"].append({
        "Type": "bind", "Source": "/fixture/postgres-init",
        "Destination": "/docker-entrypoint-initdb.d", "RW": False,
    })
    return result


class BackupTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.base = Path(self.temp.name)
        self.env = self.base / ".env"
        self.env.write_bytes(b"KEY=private-password\r\n")
        self.compose = self.base / "compose.yml"
        self.compose.write_text("services: {}\n")
        self.output = self.base / "backup"
        self.args = argparse.Namespace(directory=str(self.base), env_file=str(self.env),
                                       compose_file=[str(self.compose)], project_name="test",
                                       output=str(self.output), timeout=10, writers_stopped=True,
                                       sudo_docker=False)

    def capture(self, after=None, failure=None, before=None, first_transfer=None):
        self.calls = []
        before = before or containers()

        def transfer(args, output=None, timeout=None):
            self.calls.append(args)
            if len(self.calls) == 1 and first_transfer is not None:
                first_transfer()
            if failure and failure in args:
                output.write(b"partial-secret")
                raise backup.BackupError("Transfer failed")
            output.write(b"PGDMP\x00\xff\r\n\x80binary" if "pg_dump" in args else b"tar\x00\xff\r\n")

        with mock.patch.object(backup, "observe", side_effect=[before, after or copy.deepcopy(before)]), \
                mock.patch.object(backup, "command", side_effect=transfer):
            return backup.capture(self.args)

    def test_binary_capture_keys_and_offline_verify(self):
        result = self.capture()
        self.assertTrue(result["backupCompleted"])
        self.assertEqual((self.output / "state.dump").read_bytes(), b"PGDMP\x00\xff\r\n\x80binary")
        self.assertEqual((self.output / "configuration.env").read_bytes(), self.env.read_bytes())
        private = json.loads((self.output / "runtime-private.json").read_bytes())
        self.assertIn("OPENJIBO_USER_ENCRYPT=private-encryption", private["containers"]["api"]["environment"])
        with mock.patch.object(backup, "command", side_effect=AssertionError("Offline verify invoked Docker")):
            report = backup.verify(self.output, result["manifestSha256"])
        self.assertTrue(report["backupBytesVerified"])
        self.assertFalse(report["restoreVerified"])
        self.assertNotIn("private-", json.dumps(result))
        self.assertEqual(len(self.calls), 3)
        self.assertTrue(all(c[:2] in (["docker", "exec"], ["docker", "cp"]) for c in self.calls))

    def test_dump_failure_leaves_incomplete_directory(self):
        with self.assertRaises(backup.BackupError):
            self.capture(failure="--dbname=openjibo_memory")
        self.assertTrue(self.output.is_dir())
        self.assertFalse((self.output / "manifest.json").exists())

    def test_sudo_docker_covers_inspection_and_binary_capture(self):
        fixture = containers()
        self.args.sudo_docker = True

        def fake(args, output=None, timeout=None):
            self.assertEqual(args[:3], ["sudo", "-n", "docker"])
            if args[3] == "compose":
                return fixture[args[-1]]["Id"].encode()
            if args[3] == "inspect":
                return json.dumps([next(c for c in fixture.values() if c["Id"] == args[-1])]).encode()
            if args[3] == "ps":
                return fixture["postgres"]["Id"].encode() if args[-1] == "volume=pg-data" else b""
            self.assertIn(args[3], ("exec", "cp"))
            self.assertIsNotNone(output)
            output.write(b"fixture\x00\xff")

        with mock.patch.object(backup, "os") as platform, \
                mock.patch.object(backup, "command", side_effect=fake) as command:
            platform.name = "posix"
            platform.geteuid.return_value = 1000
            result = backup.capture(self.args)
        self.assertEqual(command.call_count, 19)
        self.assertEqual((self.output / "memory.dump").read_bytes(), b"fixture\x00\xff")
        self.assertTrue(backup.verify(self.output, result["manifestSha256"])["backupBytesVerified"])

    def test_sudo_docker_refuses_unsupported_or_root_process_before_output(self):
        self.args.sudo_docker = True
        for name, user_id in (("nt", None), ("posix", 0)):
            with self.subTest(platform=name), mock.patch.object(backup, "os") as platform, \
                    mock.patch.object(backup, "command") as command:
                platform.name = name
                platform.geteuid.return_value = user_id
                with self.assertRaisesRegex(backup.BackupError, "requires a normal user"):
                    backup.capture(self.args)
                command.assert_not_called()
                self.assertFalse(self.output.exists())

    def test_capture_refuses_configuration_too_large_to_verify_before_transfer(self):
        with mock.patch.object(backup, "RUNTIME_LIMIT", 1), self.assertRaisesRegex(
                backup.BackupError, "exceeds the backup review limit"):
            self.capture()
        self.assertFalse(self.calls)
        self.assertFalse(self.output.exists())

    def test_compose_overlay_change_leaves_an_incomplete_backup(self):
        overlay = self.base / "overlay.yml"
        original = b"services: {}\n"
        overlay.write_bytes(original)
        self.args.compose_file.append(str(overlay))

        with self.assertRaisesRegex(backup.BackupError, "changed during backup"):
            self.capture(first_transfer=lambda: overlay.write_bytes(b"services: []\n"))

        self.assertFalse((self.output / "manifest.json").exists())
        runtime = json.loads((self.output / "runtime-private.json").read_bytes())
        self.assertEqual(runtime["composeInputs"][-1], {
            "filename": "overlay.yml", "sha256": hashlib.sha256(original).hexdigest(),
        })

    def test_legacy_capture_and_verify_flag_separate_integration_retention(self):
        result = self.capture()
        expected = {"status": "separate-retention-review-required", "fileContentsVerified": False,
                    "separateRetentionReviewRequired": True}
        self.assertEqual(result["integrationCoverage"], expected)
        manifest = json.loads((self.output / "manifest.json").read_bytes())
        self.assertEqual(manifest["integrationCoverage"], expected)
        report = backup.verify(self.output, result["manifestSha256"])
        self.assertEqual(report["integrationCoverage"], expected)

    def test_standard_path_reports_configuration_only(self):
        before = containers()
        before["api"]["Config"]["Env"].append(
            "OpenJibo__UserIntegrations__PersistencePath=/data/user-integrations.json")
        result = self.capture(before=before)
        self.assertEqual(result["integrationCoverage"]["status"], "standard-volume-path-configured")
        report = backup.verify(self.output, result["manifestSha256"])
        self.assertEqual(report["integrationCoverage"]["status"], "standard-volume-path-configured")
        self.assertFalse(report["integrationCoverage"]["fileContentsVerified"])
        self.assertFalse(report["integrationCoverage"]["separateRetentionReviewRequired"])

    def test_custom_blank_relative_and_ambiguous_paths_require_review_without_path_disclosure(self):
        for values in ([], [""], ["/app/api/App_Data/private-name.json"],
                       ["/data/../private-name.json"], ["/data/other.json"],
                       ["data/user-integrations.json"], ["/data/user-integrations.json", "/private-name.json"]):
            api = containers()["api"]
            for index, value in enumerate(values):
                key = "OpenJibo__UserIntegrations__PersistencePath"
                api["Config"]["Env"].append((key if index == 0 else key.upper()) + "=" + value)
            with self.subTest(values=values):
                result = backup.integration_coverage(api)
                self.assertTrue(result["separateRetentionReviewRequired"])
                self.assertFalse(result["fileContentsVerified"])
                self.assertNotIn("private-name", json.dumps(result))

    def test_old_manifest_recomputed_and_false_coverage_refused(self):
        self.capture()
        path = self.output / "manifest.json"
        manifest = json.loads(path.read_bytes())
        del manifest["integrationCoverage"]
        path.write_text(json.dumps(manifest))
        with mock.patch.object(backup, "command", side_effect=AssertionError("Offline verify invoked Docker")):
            report = backup.verify(self.output, backup.digest(path))
        self.assertTrue(report["integrationCoverage"]["separateRetentionReviewRequired"])
        manifest["integrationCoverage"] = {"status": "standard-volume-path-configured",
                                           "fileContentsVerified": False,
                                           "separateRetentionReviewRequired": False}
        path.write_text(json.dumps(manifest))
        with self.assertRaises(backup.BackupError):
            backup.verify(self.output, backup.digest(path))

    def test_environment_provider_aliases_cannot_hide_another_path(self):
        api = containers()["api"]
        api["Config"]["Env"].append("OPENJIBO__USERINTEGRATIONS__PERSISTENCEPATH=/data/user-integrations.json")
        self.assertFalse(backup.integration_coverage(api)["separateRetentionReviewRequired"])
        api["Config"]["Env"].append("OpenJibo:UserIntegrations:PersistencePath=/private-name.json")
        report = backup.integration_coverage(api)
        self.assertTrue(report["separateRetentionReviewRequired"])
        self.assertNotIn("private-name", json.dumps(report))

    def test_coverage_uses_the_runtime_snapshot_that_passed_the_manifest_check(self):
        result = self.capture()
        runtime_path = self.output / "runtime-private.json"
        open_file = Path.open
        runtime_reads = 0

        def tracked_open(path, mode="r", *args, **kwargs):
            nonlocal runtime_reads
            if path == runtime_path and mode == "rb":
                runtime_reads += 1
                if runtime_reads > 1:
                    raise AssertionError("Coverage must not reopen verified runtime bytes")
            return open_file(path, mode, *args, **kwargs)

        with mock.patch.object(Path, "open", tracked_open):
            report = backup.verify(self.output, result["manifestSha256"])
        self.assertEqual(runtime_reads, 1)
        self.assertEqual(report["integrationCoverage"], result["integrationCoverage"])

    def test_oversized_retained_configuration_refused(self):
        self.capture()
        runtime_path = self.output / "runtime-private.json"
        runtime_path.write_bytes(b" " * 1048577)
        path = self.output / "manifest.json"
        manifest = json.loads(path.read_bytes())
        manifest["files"]["runtime-private.json"] = {
            "sha256": backup.digest(runtime_path), "bytes": runtime_path.stat().st_size}
        path.write_text(json.dumps(manifest))
        with self.assertRaises(backup.BackupError):
            backup.verify(self.output, backup.digest(path))

    def test_restart_during_capture_refuses_completion(self):
        after = containers()
        after["api"]["State"]["StartedAt"] = "new-start"
        with self.assertRaises(backup.BackupError):
            self.capture(after=after)
        self.assertFalse((self.output / "manifest.json").exists())

    def test_postgres_mount_order_does_not_invalidate_backup(self):
        before = containers()
        after = copy.deepcopy(before)
        after["postgres"]["Mounts"].reverse()

        result = self.capture(before=before, after=after)

        self.assertTrue(result["backupCompleted"])
        self.assertTrue(backup.verify(self.output, result["manifestSha256"])["backupBytesVerified"])

    def test_changed_postgres_mount_refuses_completion(self):
        before = containers()
        after = copy.deepcopy(before)
        after["postgres"]["Mounts"].reverse()
        after["postgres"]["Mounts"][0]["Source"] = "/fixture/different-postgres-init"

        with self.assertRaisesRegex(backup.BackupError, "changed during backup"):
            self.capture(before=before, after=after)
        self.assertFalse((self.output / "manifest.json").exists())

    def test_postgres_health_probe_changes_do_not_invalidate_backup(self):
        after = containers()
        after["postgres"]["State"]["Health"] = {"Log": ["new probe"]}
        self.assertTrue(self.capture(after=after)["backupCompleted"])

    def test_existing_output_is_never_overwritten(self):
        self.output.mkdir()
        sentinel = self.output / "sentinel"
        sentinel.write_bytes(b"keep")
        with self.assertRaises(FileExistsError):
            self.capture()
        self.assertEqual(sentinel.read_bytes(), b"keep")

    def test_acknowledgement_required_before_docker(self):
        self.args.writers_stopped = False
        with mock.patch.object(backup, "command") as command, self.assertRaises(backup.BackupError):
            backup.capture(self.args)
        command.assert_not_called()
        self.assertFalse(self.output.exists())

    def test_tampered_missing_extra_and_rewritten_manifest_refused(self):
        result = self.capture()
        state = self.output / "state.dump"
        original = state.read_bytes()
        state.write_bytes(b"X" * len(original))
        with self.assertRaises(backup.BackupError):
            backup.verify(self.output, result["manifestSha256"])
        state.write_bytes(original)
        extra = self.output / "unexpected"
        extra.touch()
        with self.assertRaises(backup.BackupError):
            backup.verify(self.output, result["manifestSha256"])
        extra.unlink()
        state.unlink()
        with self.assertRaises(backup.BackupError):
            backup.verify(self.output, result["manifestSha256"])
        state.write_bytes(original)
        with self.assertRaises(backup.BackupError):
            backup.verify(self.output, "a" * 64)

    def test_duplicate_manifest_keys_refused(self):
        self.capture()
        manifest = self.output / "manifest.json"
        original = manifest.read_text()
        manifest.write_text(original.replace('"schema":', '"schema": "duplicate", "schema":', 1))
        with self.assertRaises(backup.BackupError):
            backup.verify(self.output, backup.digest(manifest))

    def test_verify_checks_the_size_of_the_same_stream_it_hashes(self):
        self.capture()
        bundle_member = self.output / "state.dump"
        expanded = bundle_member.read_bytes() + b"extra"
        manifest = self.output / "manifest.json"
        data = json.loads(manifest.read_bytes())
        data["files"]["state.dump"]["sha256"] = hashlib.sha256(expanded).hexdigest()
        manifest.write_text(json.dumps(data))
        pin = backup.digest(manifest)
        open_file = Path.open

        def open_snapshot(path, *args, **kwargs):
            return io.BytesIO(expanded) if path == bundle_member else open_file(path, *args, **kwargs)

        with mock.patch.object(Path, "open", new=open_snapshot), self.assertRaisesRegex(
                backup.BackupError, "member checksum or size mismatch"):
            backup.verify(self.output, pin)

    def test_malformed_manifest_shapes_are_refused(self):
        self.capture()
        path = self.output / "manifest.json"
        valid = json.loads(path.read_bytes())
        invalid_record = copy.deepcopy(valid)
        invalid_record["files"]["state.dump"] = []
        for value in ([], {"schema": backup.SCHEMA, "files": []}, invalid_record):
            path.write_text(json.dumps(value))
            with self.subTest(value=value), self.assertRaises(backup.BackupError):
                backup.verify(self.output, backup.digest(path))

    def test_link_member_refused(self):
        result = self.capture()
        target = self.output / "state.dump"
        original = self.base / "original"
        target.rename(original)
        try:
            target.symlink_to(original)
        except OSError:
            self.skipTest("Host does not allow unprivileged symlink creation")
        with self.assertRaises(backup.BackupError):
            backup.verify(self.output, result["manifestSha256"])

    def test_running_or_paused_api_wrong_labels_and_custom_storage_refused(self):
        mutations = [
            lambda c: c["api"]["State"].update(Running=True, Status="running"),
            lambda c: c["api"]["State"].update(Paused=True),
            lambda c: c["api"]["Config"]["Labels"].update({"com.docker.compose.project": "other"}),
            lambda c: c["api"]["Config"]["Env"].append("OpenJibo__State__ConnectionString=private-other-db"),
            lambda c: c["api"]["Config"]["Env"].append("OPENJIBO_PERSONAL_MEMORY_SQL_CONNECTION_STRING=other"),
            lambda c: c["api"]["Mounts"].append({"Type": "volume", "Destination": "/data/media", "Name": "other"}),
            lambda c: c["api"]["Mounts"][0].update(Type="bind"),
            lambda c: c["migrate"]["Config"]["Env"].append("OPENJIBO_USER_SALT=other"),
        ]
        for mutate in mutations:
            candidate = containers()
            mutate(candidate)
            with self.subTest(mutate=mutate), self.assertRaises(backup.BackupError):
                backup.validate_containers(candidate, "test")

    def test_other_running_volume_writer_refused(self):
        fixture = containers()

        def fake(args, **unused):
            if args[:2] == ["docker", "inspect"]:
                return json.dumps([next(c for c in fixture.values() if c["Id"] == args[-1])]).encode()
            if args[:2] == ["docker", "ps"]:
                return b"other-container\n"
            return fixture[args[-1]]["Id"].encode()

        with mock.patch.object(backup, "command", side_effect=fake), self.assertRaises(backup.BackupError):
            backup.observe(["docker"], ["docker", "compose"], "test")

    def test_subprocess_binary_output_and_error_redaction(self):
        with tempfile.TemporaryFile() as stream:
            with mock.patch.object(backup.subprocess, "run", return_value=subprocess.CompletedProcess([], 0)) as run:
                backup.command(["docker", "exec"], output=stream)
                self.assertIs(run.call_args.kwargs["stdout"], stream)
                self.assertNotIn("text", run.call_args.kwargs)
        for fault in (OSError("private-password"), subprocess.TimeoutExpired("private-password", 1)):
            with mock.patch.object(backup.subprocess, "run", side_effect=fault), self.assertRaises(backup.BackupError) as error:
                backup.command(["docker"])
            self.assertNotIn("private-password", str(error.exception))


if __name__ == "__main__":
    unittest.main()
