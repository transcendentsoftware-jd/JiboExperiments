"""Verify that committed preview tools work outside a source checkout."""

import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest
import zipfile


ROOT = Path(__file__).resolve().parents[2]
BUILDER = ROOT / "OpenJibo/scripts/cloud/build-published-preview-tools.py"
VERSION = "runtime-preview-41768412801"
DIGEST = "376fc6636319a7819125edb44ba4e0bc3813d483ad127f2ae9e44743d0feb857"


def run(script, *args, cwd, check=True):
    return subprocess.run([sys.executable, "-I", "-B", str(script), *map(str, args)],
                          cwd=cwd, check=check, capture_output=True, text=True, timeout=60)


class PreviewToolsTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        scratch = tempfile.TemporaryDirectory(prefix="openjibo-tools-")
        cls.addClassCleanup(scratch.cleanup)
        cls.scratch = Path(scratch.name).resolve()
        cls.commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
        cls.bundle = cls.scratch / "preview-tools.zip"
        cls.receipt = json.loads(run(BUILDER, "--commit", cls.commit, "--output", cls.bundle,
                                     cwd=cls.scratch).stdout)

    def test_committed_bundle_matches_source_and_rebuilds_byte_for_byte(self):
        second = self.scratch / "second.zip"
        self.assertEqual(json.loads(run(BUILDER, "--commit", self.commit, "--output", second,
                                        cwd=self.scratch).stdout), self.receipt)
        self.assertEqual(self.bundle.read_bytes(), second.read_bytes())
        self.assertEqual(self.receipt["sourceRevision"], self.commit)
        self.assertEqual(self.receipt["archiveSha256"], hashlib.sha256(self.bundle.read_bytes()).hexdigest())
        with zipfile.ZipFile(self.bundle) as archive:
            manifest = json.loads(archive.read("MANIFEST.json"))
            members = set(archive.namelist())
            self.assertEqual(len(archive.namelist()), 15)
            self.assertEqual(members, set(manifest["sha256"]) | {"MANIFEST.json"})
            self.assertEqual(manifest["schema"], "openjibo.preview-tools.v1")
            self.assertEqual(manifest["sourceRevision"], self.commit)
            for name, digest in manifest["sha256"].items():
                if name == "README.md":
                    path = "OpenJibo/docs/standalone-preview-tools.md"
                elif name == "LICENSE":
                    path = "LICENSE"
                else:
                    self.assertRegex(name, r"^scripts/cloud/[a-z0-9-]+\.py$")
                    path = "OpenJibo/" + name
                source = subprocess.check_output(["git", "show", f"{self.commit}:{path}"], cwd=ROOT)
                self.assertEqual(archive.read(name), source)
                self.assertEqual(hashlib.sha256(source).hexdigest(), digest)

    def test_extracted_tools_can_plan_and_load_without_a_checkout(self):
        tools = self.scratch / "standalone"
        with zipfile.ZipFile(self.bundle) as archive:
            archive.extractall(tools)
        inventory = set(tools.rglob("*"))
        target = self.scratch / "new-preview"
        result = json.loads(run(tools / "scripts/cloud/prepare-published-starter.py",
                                "--channel", "preview", "--version", VERSION, "--cpu-profile",
                                "portable", "--destination", target, "--plan", cwd=tools).stdout)
        self.assertEqual(result["archive_sha256"], DIGEST)
        self.assertFalse(target.exists())
        for tool in ("launch-published-starter", "backup-self-hosted", "stage-published-portable-upgrade",
                     "restore-published-portable-preview", "verify-runtime-migration-upgrade",
                     "inspect-openjibo-host", "prepare-self-hosted-readiness"):
            self.assertIn("usage:", run(tools / f"scripts/cloud/{tool}.py", "--help", cwd=tools).stdout)
        self.assertEqual(set(tools.rglob("*")), inventory)

    def test_extracted_readiness_tool_verifies_synthetic_conversion_target(self):
        tools = self.scratch / "handoff-tools"
        with zipfile.ZipFile(self.bundle) as archive:
            archive.extractall(tools)
        check = ROOT / "OpenJibo/tests/check_self_hosted_readiness.py"
        packet = self.scratch / "synthetic-target"
        run(check, "--output", packet, "--source-revision", self.commit, cwd=self.scratch)
        original_receipt = json.loads((packet / "target-verification.json").read_bytes())
        verifier = tools / "scripts/cloud/prepare-self-hosted-readiness.py"
        received = packet / "received-packet"
        receipt = json.loads(run(verifier, "--verify-target", received, original_receipt["reportSha256"],
                                 cwd=tools).stdout)
        self.assertEqual(receipt, original_receipt)
        self.assertTrue(receipt["targetVerified"])
        self.assertFalse(receipt["readyForApply"])
        with (received / "target.json").open("ab") as edited:
            edited.write(b"\n")
        rejected = run(verifier, "--verify-target", received, original_receipt["reportSha256"],
                       cwd=tools, check=False)
        self.assertEqual(rejected.returncode, 2)
        self.assertEqual(rejected.stdout, "")

    def test_refuses_mutable_source_reference_and_existing_output(self):
        output = self.scratch / "must-not-exist.zip"
        invalid = run(BUILDER, "--commit", "main", "--output", output, cwd=self.scratch, check=False)
        self.assertIn("full Git commit ID", invalid.stderr)
        self.assertFalse(output.exists())
        previous = self.bundle.read_bytes()
        existing = run(BUILDER, "--commit", self.commit, "--output", self.bundle,
                       cwd=self.scratch, check=False)
        self.assertIn("Choose a new ZIP path", existing.stderr)
        self.assertEqual(previous, self.bundle.read_bytes())


if __name__ == "__main__":
    unittest.main()
