"""Offline checks for the optional native inventory and legacy receipt."""

import hashlib
import json
from pathlib import Path
import runpy
import shutil
import subprocess
import tempfile
import unittest


HERE = Path(__file__).resolve().parent
COLLECTOR = runpy.run_path(str(HERE / "capture-study-startup-ota.py"))


@unittest.skipUnless(shutil.which("sh") and shutil.which("node"), "Requires sh and Node.js")
class StudyPreflightTests(unittest.TestCase):
    def test_optional_native_inventory_keeps_receipt_strict_and_private(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            files = {
                "proc/sys/kernel/random/boot_id": "11111111-2222-3333-4444-555555555555",
                "etc/init.d/S78jibo-system-manager": "#!/bin/sh\nexit 0\n",
                "usr/local/bin/jibo-system-manager": "fixture manager",
                "usr/local/lib/libJiboSystemManager.so": "fixture library",
                "usr/local/etc/jibo-system-manager.json": json.dumps({
                    "SystemManager": {"skill": {"path": {"devs": ["/private/skills"], "jibo": []}}},
                    "WebCore": {"serverPort": 8585, "credential": "private-fixture-value"},
                }),
            }
            for name, value in files.items():
                path = root / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(value, encoding="utf-8")
            (root / "etc/init.d/S78jibo-system-manager").chmod(0o755)
            (root / "proc/self/ns").mkdir(parents=True)
            (root / "proc/self/ns/mnt").symlink_to("mnt:[12345]")

            def collect(*arguments):
                output = subprocess.check_output(
                    ["sh", str(HERE / "study-startup-ota-preflight.sh"), *arguments,
                     "--fixture", folder],
                    timeout=10,
                )
                self.assertNotIn(b"private-fixture-value", output)
                self.assertNotIn(b"/private/skills", output)
                self.assertNotIn(b"12345", output)
                # Only the host parser's scope check is bypassed for this fixture.
                self.assertIn(b"scope=fixture\n", output)
                return output.replace(b"scope=fixture\n", b"scope=study-observation\n", 1)

            parse = COLLECTOR["parse_snapshot"]
            legacy = collect()
            self.assertNotIn("nativeManagerSha256", parse(legacy))
            with self.assertRaises(ValueError):
                parse(legacy, native_inventory=True)
            expanded = collect("--native-inventory")
            with self.assertRaises(ValueError):
                parse(expanded)
            observed = parse(expanded, native_inventory=True)
            for field, name in [
                ("nativeBootEntrySha256", "etc/init.d/S78jibo-system-manager"),
                ("nativeManagerSha256", "usr/local/bin/jibo-system-manager"),
                ("nativeManagerLibrarySha256", "usr/local/lib/libJiboSystemManager.so"),
            ]:
                self.assertEqual(observed[field], hashlib.sha256((root / name).read_bytes()).hexdigest())
            self.assertEqual(observed["nativeBootEntryExecutable"], "true")
            self.assertEqual(observed["nativeDiscoveryConfigShapeRecognized"], "true")
            self.assertEqual(observed["mountNamespaceVisible"], "true")
            self.assertEqual(observed["mountToolsInPath"], "false")
            with self.assertRaises(ValueError):
                parse(expanded.replace(b"mountToolsInPath=false", b"mountToolsInPath=unknown"),
                      native_inventory=True)

            library = root / "usr/local/lib/libJiboSystemManager.so"
            library.rename(library.with_name("other.so"))
            library.symlink_to("other.so")
            (root / "usr/local/etc/jibo-system-manager.json").write_text("{}", encoding="utf-8")
            unverified = parse(collect("--native-inventory"), native_inventory=True)
            self.assertEqual(unverified["nativeManagerLibrarySha256"], "unverified")
            self.assertEqual(unverified["nativeDiscoveryConfigShapeRecognized"], "false")


if __name__ == "__main__":
    unittest.main()
