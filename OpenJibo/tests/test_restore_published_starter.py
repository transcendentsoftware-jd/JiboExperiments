"""Offline checks for separately restoring a reviewed portable preview."""
import hashlib
import importlib.util
import io
import json
from pathlib import Path
import tarfile
import tempfile
import unittest
from unittest.mock import Mock, patch


ROOT = Path(__file__).resolve().parents[1]
PATH = ROOT / "scripts/cloud/restore-published-portable-preview.py"
SPEC = importlib.util.spec_from_file_location("portable_restore", PATH)
restore = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(restore)


class PortableRestoreTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)

    def make_archive(self, entry, member_type=tarfile.REGTYPE):
        path = self.root / "api-data.tar"
        with tarfile.open(path, "w") as archive:
            member = tarfile.TarInfo(entry)
            member.type = member_type
            if member_type == tarfile.REGTYPE:
                member.size = 3
                archive.addfile(member, io.BytesIO(b"jib"))
            else:
                member.linkname = "../../outside"
                archive.addfile(member)
        return path

    def test_safe_volume_archive_paths_are_accepted(self):
        restore.check_volume_archive(self.make_archive("./media/study-marker.bin"))

    def test_restore_rejects_out_of_volume_paths_and_links(self):
        for name, member_type in (("../private", tarfile.REGTYPE),
                                 ("/absolute/path", tarfile.REGTYPE),
                                 ("media/folder\\file", tarfile.REGTYPE),
                                 ("media/a", tarfile.SYMTYPE),
                                 ("media/a", tarfile.LNKTYPE)):
            with self.subTest(name=name, member_type=member_type):
                with self.assertRaisesRegex(ValueError, "unsafe member"):
                    restore.check_volume_archive(self.make_archive(name, member_type))

    def test_restore_member_refuses_data_changed_after_backup_verification(self):
        path = self.root / "state.dump"
        path.write_bytes(b"changed")
        verified = {"state.dump": {"sha256": hashlib.sha256(b"original").hexdigest(), "bytes": 8}}
        command = Mock()
        with self.assertRaisesRegex(ValueError, "payload changed"):
            restore.restore_member(command, self.root, "state.dump", verified, "exec")
        command.assert_not_called()

    def test_restore_member_passes_exact_bytes_to_docker(self):
        path = self.root / "state.dump"
        data = b"jibo\r\n\x00"
        path.write_bytes(data)
        verified = {"state.dump": {"sha256": hashlib.sha256(data).hexdigest(), "bytes": len(data)}}

        def command(*args, stdin, timeout):
            self.assertEqual(args, ("exec", "-i", "synthetic"))
            self.assertEqual(stdin.read(), data)
            self.assertEqual(timeout, 600)

        restore.restore_member(command, self.root, "state.dump", verified, "exec", "-i", "synthetic")

    def test_conflicting_volume_without_compose_label_is_refused(self):
        command = Mock(side_effect=[b"", b"", b"", b"test_api-data", b""])
        with self.assertRaisesRegex(ValueError, "already in use"):
            restore.check_new_project(command, "test", {"api": "test_api-data", "postgres": "test_postgres-data"})

    def test_same_project_or_port_refused_before_opening_backup_or_docker(self):
        for project, port in (("openjibo-source", 20002), ("openjibo-restore", 20001)):
            with self.subTest(project=project, port=port), patch.object(restore.stage, "plain_directory") as directory:
                args = Mock(original_project="openjibo-source", original_port=20001, project=project, port=port)
                with self.assertRaisesRegex(ValueError, "separate recovery project and loopback port"):
                    restore.restore(args)
                directory.assert_not_called()

    def test_missing_integration_coverage_refuses_automated_recovery(self):
        with patch.object(restore.backup, "verify",
                          return_value={"integrationCoverage": {"separateRetentionReviewRequired": True}}):
            with self.assertRaisesRegex(ValueError, "manual recovery"):
                restore.checked_backup(self.root, "unused", self.root, 19999, "unused")

    def test_rendered_recovery_must_match_the_captured_services(self):
        services = ("api", "migrate", "postgres")
        runtime = {"containers": {name: {"imageReference": name,
                    "environment": ["PASSWORD=original", "EMPTY=", "PATH=/bin"]} for name in services}}
        config = {"services": {name: {"image": name, "environment": {"PASSWORD": "original", "EMPTY": ""}}
                               for name in services}}
        command = Mock(side_effect=lambda *args: json.dumps(config).encode())
        restore.verify_recovery_configuration(command, ("compose",), runtime)
        command.assert_called_once_with("compose", "config", "--format", "json")

        for service in services:
            with self.subTest(service=service):
                settings = config["services"][service]["environment"]
                settings["PASSWORD"] = "changed"
                with self.assertRaisesRegex(ValueError, f"backed-up {service} container") as error:
                    restore.verify_recovery_configuration(command, ("compose",), runtime)
                self.assertNotIn("changed", str(error.exception))
                settings["PASSWORD"] = "original"
        config["services"]["api"]["environment"]["EMPTY"] = None
        with self.assertRaisesRegex(ValueError, "backed-up api container"):
            restore.verify_recovery_configuration(command, ("compose",), runtime)


if __name__ == "__main__":
    unittest.main()
