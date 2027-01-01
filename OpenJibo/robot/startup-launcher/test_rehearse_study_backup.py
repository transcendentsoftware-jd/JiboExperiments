"""Linux fixture for the Ubuntu runner, with synthetic block-device commands."""

import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

BUNDLE = os.environ.get("OPENJIBO_OFFLINE_PROVISIONING_V3_ZIP")
RUNNER = Path(__file__).with_name("rehearse-study-backup.sh")
SHIM = """#!/usr/bin/env python3
import os, pathlib, subprocess, sys

tool = pathlib.Path(sys.argv[0]).name
args = sys.argv[1:]
case = os.environ["FIXTURE_CASE"]
if tool == "sudo":
    if args != ["-v"]:
        assert args[0] == "-n"
        result = subprocess.run(args[1:], check=False)
        if case == "failed-apply" and args[1] == "python3" and "apply" in args:
            assert result.returncode == 0
            sys.exit(88)
        sys.exit(result.returncode)
elif tool == "losetup":
    if args[0] == "-j" and case == "reuse":
        print("/dev/loop99: [0000]:1 (" + args[1] + ")")
    elif args[0] == "--find":
        assert args[1:4] == ["--show", "--read-only", "--partscan"]
        print("/dev/loop99")
    elif args[0] == "--detach":
        assert case != "reuse" and args[1] == "/dev/loop99"
        pathlib.Path(os.environ["FIXTURE_DETACH"]).touch()
elif tool == "lsblk":
    assert args[0] == "-dnro"
    print("1" if args[1] == "RO" else {"p4": "services", "p5": "var"}[args[2][-2:]])
elif tool == "debugfs":
    assert args[0] == "-R"
    configs = {
        "/etc/jibo-server-service.json": '{"NotificationSubsystem":{"serverURLSuffix":"-stock.example.test"}}',
        "/jibo/mode.json": '{"mode":"oobe"}',
    }
    command = args[1].split()
    if command[:2] == ["ls", "-p"]:
        for name, data in configs.items():
            if name.startswith(command[2] + "/"):
                print(f"/1/100644/0/0/{pathlib.Path(name).name}/{len(data)}/")
        if case == "existing-jetstream" and command[2] == "/etc":
            print("/2/100644/0/0/jibo-jetstream-service.json/9/")
    else:
        assert command[:2] == ["dump", "-p"]
        pathlib.Path(command[3]).write_text(configs[command[2]])
"""


@unittest.skipUnless(sys.platform.startswith("linux") and BUNDLE, "Requires Linux and the pinned v3 ZIP")
class StudyBackupRunnerTests(unittest.TestCase):
    def test_runner_records_verified_rollback_and_handles_apply_failure(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            image = root / "synthetic.img"
            image.write_bytes(b"Synthetic image placeholder. Device commands are simulated.")
            digest = hashlib.sha256(image.read_bytes()).hexdigest()
            bundle = Path(BUNDLE)
            bundle_digest = hashlib.sha256(bundle.read_bytes()).hexdigest()
            for tool in ("sudo", "losetup", "lsblk", "udevadm", "debugfs"):
                shim = root / tool
                shim.write_text(SHIM, encoding="utf-8")
                shim.chmod(0o700)
            for case, exit_code in (("reuse", 0), ("failed-apply", 88), ("existing-jetstream", 1)):
                with self.subTest(case=case):
                    detached = root / case
                    env = dict(os.environ, FIXTURE_CASE=case, FIXTURE_DETACH=str(detached),
                               PATH=str(root) + os.pathsep + os.environ["PATH"])
                    command = ["bash", str(RUNNER), str(image), digest, str(bundle), bundle_digest]
                    result = subprocess.run(command, env=env, text=True, capture_output=True, timeout=30)
                    self.assertEqual(result.returncode, exit_code, result.stderr)
                    prefix = "Private rehearsal directory is "
                    work = Path(next(line[len(prefix):] for line in result.stdout.splitlines()
                                     if line.startswith(prefix)))
                    self.addCleanup(shutil.rmtree, work)
                    self.assertEqual(detached.exists(), case != "reuse")
                    if case == "existing-jetstream":
                        self.assertFalse((work / "prepare.json").exists())
                        continue
                    receipt = json.loads((work / "final-status.json").read_bytes())
                    self.assertTrue(receipt["baselineRestored"])
                    self.assertEqual(receipt["pendingStagedFiles"], 0)
                    self.assertFalse(receipt["unexpectedChanges"])
                    self.assertNotIn("synthetic-study-secret", result.stdout + result.stderr)


if __name__ == "__main__":
    unittest.main()
