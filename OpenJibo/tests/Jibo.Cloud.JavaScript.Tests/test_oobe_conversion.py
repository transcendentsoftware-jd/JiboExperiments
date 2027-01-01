import hashlib
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "robot" / "startup-launcher"))
import oobe_conversion as conversion


class OobeConversionTest(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.stock = {
            conversion.MAIN: (b"class Fixture {\r\n    open() {\r\n" + conversion.ANCHOR
                              + b"        });\r\n    }\r\n}\r\n"),
            conversion.MODE: conversion.CONVERSION_MODE,
            conversion.CONFIG: b'{"services":{"SkillsService":{"singleSkill":true}}}\n',
        }
        fixture_baseline = {path: hashlib.sha256(data).hexdigest() for path, data in self.stock.items()}
        baseline = patch.object(conversion, "BASELINE", fixture_baseline)
        baseline.start()
        self.addCleanup(baseline.stop)
        for path, data in self.stock.items():
            destination = self.root / path
            destination.parent.mkdir(parents=True)
            destination.write_bytes(data)
        (self.root / conversion.SKILL.parent).mkdir(parents=True)

    def snapshot(self):
        return {path.relative_to(self.root): path.read_bytes()
                for path in self.root.rglob("*") if path.is_file()}

    def test_apply_and_exact_rollback_with_two_boot_markers(self):
        main = self.root / conversion.MAIN
        mode_before = main.stat().st_mode
        baseline = self.snapshot()
        self.assertEqual(conversion.convert(self.root, "apply"), "Welcome staged")
        self.assertEqual(main.read_bytes().replace(conversion.HOOK, b"", 1), baseline[conversion.MAIN])
        self.assertEqual(main.stat().st_mode, mode_before)
        self.assertEqual((self.root / conversion.CONFIG).read_bytes(), baseline[conversion.CONFIG])
        self.assertEqual((self.root / conversion.MODE).read_bytes(), baseline[conversion.MODE])
        adapter = self.root / conversion.ADAPTER
        for boot in ("1", "2"):
            (adapter / ("attempted-924f691e-aeba-4622-887d-34243a00000" + boot)).touch()
        (adapter / "pending").unlink()  # onboarding completed or abandoned
        self.assertEqual(conversion.convert(self.root, "rollback"), "Stock baseline restored")
        self.assertEqual(self.snapshot(), baseline)
        self.assertEqual(main.stat().st_mode, mode_before)
        self.assertFalse(adapter.exists())
        self.assertFalse((self.root / conversion.SKILL).exists())
        self.assertEqual(conversion.convert(self.root, "rollback"), "Stock baseline verified")

    def test_rollback_recovers_a_partially_staged_conversion(self):
        original = self.snapshot()
        with patch.object(conversion, "replace_file", side_effect=OSError("simulated interruption")):
            with self.assertRaises(OSError):
                conversion.convert(self.root, "apply")
        self.assertEqual(conversion.convert(self.root, "rollback"), "Stock baseline restored")
        self.assertEqual(self.snapshot(), original)

    def prepare_factory_mode(self):
        original_mode = b'{ "mode": "oobe" }\r\n'
        mode = self.root / conversion.MODE
        mode.write_bytes(original_mode)
        mode.chmod(0o640)
        pin = patch.object(conversion, "FACTORY_MODE_SHA256", hashlib.sha256(original_mode).hexdigest())
        pin.start()
        self.addCleanup(pin.stop)
        return mode

    def test_explicit_factory_transition_and_repeatable_rollback(self):
        mode = self.prepare_factory_mode()
        original = self.snapshot()
        metadata = mode.stat()
        with self.assertRaisesRegex(ValueError, "Unsupported study baseline"):
            conversion.convert(self.root, "apply")
        self.assertEqual(self.snapshot(), original)
        self.assertEqual(conversion.convert(self.root, "apply", from_factory=True), "Welcome staged")
        self.assertEqual(mode.read_bytes(), conversion.CONVERSION_MODE)
        saved = self.root / conversion.ADAPTER / conversion.SAVED_MODE
        self.assertEqual(saved.read_bytes(), original[conversion.MODE])
        self.assertEqual(conversion.convert(self.root, "rollback"), "Stock baseline restored")
        self.assertEqual(self.snapshot(), original)
        self.assertEqual(mode.stat().st_mode, metadata.st_mode)
        self.assertEqual(conversion.convert(self.root, "rollback"), "Stock baseline verified")

    def test_factory_recovery_before_mode_write_and_after_interrupted_rollback(self):
        mode = self.prepare_factory_mode()
        original = self.snapshot()
        replace = conversion.replace_file

        def fail_at_mode(path, data, metadata):
            if path == mode:
                raise OSError("mode write interrupted")
            replace(path, data, metadata)

        with patch.object(conversion, "replace_file", side_effect=fail_at_mode):
            with self.assertRaisesRegex(OSError, "mode write interrupted"):
                conversion.convert(self.root, "apply", from_factory=True)
        self.assertEqual(conversion.convert(self.root, "rollback"), "Stock baseline restored")
        self.assertEqual(self.snapshot(), original)

        conversion.convert(self.root, "apply", from_factory=True)

        def fail_at_main(path, data, metadata):
            if path == self.root / conversion.MAIN:
                raise OSError("SSM restore interrupted")
            replace(path, data, metadata)

        with patch.object(conversion, "replace_file", side_effect=fail_at_main):
            with self.assertRaisesRegex(OSError, "SSM restore interrupted"):
                conversion.convert(self.root, "rollback")
        self.assertEqual(mode.read_bytes(), original[conversion.MODE])
        self.assertEqual(conversion.convert(self.root, "rollback"), "Stock baseline restored")
        self.assertEqual(self.snapshot(), original)

    def test_factory_rollback_refuses_mode_drift_or_damaged_journal(self):
        mode = self.prepare_factory_mode()
        conversion.convert(self.root, "apply", from_factory=True)
        mode.write_bytes(b'{"mode":"normal"}')
        changed = self.snapshot()
        with self.assertRaisesRegex(ValueError, "Study mode changed"):
            conversion.convert(self.root, "rollback")
        self.assertEqual(self.snapshot(), changed)
        mode.write_bytes(conversion.CONVERSION_MODE)
        saved = self.root / conversion.ADAPTER / conversion.SAVED_MODE
        saved.write_bytes(b'{"mode":"normal"}')
        changed = self.snapshot()
        with self.assertRaisesRegex(ValueError, "Saved factory mode"):
            conversion.convert(self.root, "rollback")
        self.assertEqual(self.snapshot(), changed)

    def test_factory_apply_refuses_a_payload_with_stale_boot_hashes(self):
        self.prepare_factory_mode()
        original = self.snapshot()
        content = conversion.content

        def changed_content(path):
            data = content(path)
            return data + b"\n// newer Welcome build\n" if path.name == "wifi-setup.js" else data

        with patch.object(conversion, "content", side_effect=changed_content):
            with self.assertRaisesRegex(ValueError, "boot observer hashes"):
                conversion.convert(self.root, "apply", from_factory=True)
        self.assertEqual(self.snapshot(), original)

    def test_conflicts_refuse_before_making_changes(self):
        main = self.root / conversion.MAIN
        main.write_bytes(b"foreign SSM")
        baseline = self.snapshot()
        with self.assertRaisesRegex(ValueError, "Unsupported study baseline"):
            conversion.convert(self.root, "apply")
        self.assertEqual(self.snapshot(), baseline)
        main.write_bytes(self.stock[conversion.MAIN])
        conversion.convert(self.root, "apply")
        (self.root / conversion.SKILL / "foreign").write_bytes(b"owner file")
        baseline = self.snapshot()
        with self.assertRaisesRegex(ValueError, "Unexpected conversion file"):
            conversion.convert(self.root, "rollback")
        self.assertEqual(self.snapshot(), baseline)


if __name__ == "__main__":
    unittest.main()
