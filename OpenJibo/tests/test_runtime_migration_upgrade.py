import importlib.util
import io
from pathlib import Path
import tarfile
import unittest


ROOT = Path(__file__).resolve().parents[2]
spec = importlib.util.spec_from_file_location(
    "migration_verifier", ROOT / "OpenJibo/scripts/cloud/verify-runtime-migration-upgrade.py")
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)


def archive(entries):
    stream = io.BytesIO()
    with tarfile.open(fileobj=stream, mode="w") as tar:
        root = tarfile.TarInfo("PostgreSql")
        root.type = tarfile.DIRTYPE
        tar.addfile(root)
        for name, data in entries:
            member = tarfile.TarInfo(name)
            member.size = len(data)
            tar.addfile(member, io.BytesIO(data))
    return stream


class MigrationUpgradeTests(unittest.TestCase):
    def test_accepts_original_bytes_plus_new_migration(self):
        before = {"001_init.sql": b"select 1;\n"}
        after = verifier.read_scripts(archive([
            ("PostgreSql/001_init.sql", b"select 1;\n"),
            ("PostgreSql/002_new.state.sql", b"select 2;\n"),
        ]))
        result = verifier.compare(before, after)
        self.assertTrue(result["compatible"])
        self.assertEqual(result["preservedCount"], 1)
        self.assertEqual(result["added"], ["002_new.state.sql"])

    def test_rejects_line_ending_drift_and_missing_history(self):
        before = {"001_init.sql": b"select 1;\n", "002_add.sql": b"select 2;\n"}
        after = {"001_init.sql": b"select 1;\r\n", "003_new.sql": b"select 3;\r\n"}
        result = verifier.compare(before, after)
        self.assertFalse(result["compatible"])
        self.assertEqual(result["changed"], ["001_init.sql"])
        self.assertEqual(result["missing"], ["002_add.sql"])
        self.assertEqual(result["noncanonical"], ["001_init.sql", "003_new.sql"])

    def test_rejects_unsafe_and_duplicate_archive_members(self):
        for entries in [
            [("PostgreSql/../001_init.sql", b"select 1;\n")],
            [("PostgreSql/001_init.sql", b"select 1;\n"), ("PostgreSql/001_INIT.sql", b"select 1;\n")],
        ]:
            with self.subTest(entries=entries), self.assertRaises(ValueError):
                verifier.read_scripts(archive(entries))

    def test_publisher_checks_before_push_and_binds_checked_image(self):
        workflow = (ROOT / ".github/workflows/openjibo-runtime-preview-publish.yml").read_text()
        self.assertLess(workflow.index("verify-runtime-migration-upgrade.py"),
                        workflow.index('docker push "$tag"'))
        self.assertIn('--baseline-release runtime-preview-41768412801 --cpu-profile "$CPU_PROFILE"', workflow)
        self.assertIn('.compatible == true and .candidateImageId == $image', workflow)


if __name__ == "__main__":
    unittest.main()
