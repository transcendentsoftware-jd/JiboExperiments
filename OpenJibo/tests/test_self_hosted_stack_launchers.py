"""Exercise the Bash and PowerShell source launchers through a Docker stub."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest


SOURCE = Path(__file__).resolve().parents[1]
IMAGE = "registry.example/openjibo/runtime@sha256:" + "a" * 64
CONFIG = ["compose", "config", "--quiet"]
BUILD = ["compose", "build", "api"]
DEFAULT_SOURCE_IMAGE = "openjibo-cloud:self-hosted"
REHEARSAL_TAG = "host-rehearsal"
REHEARSAL_IMAGE = f"openjibo-cloud:{REHEARSAL_TAG}"
INSPECT = ["image", "inspect", DEFAULT_SOURCE_IMAGE]
UP = ["compose", "up", "-d", "--no-build"]


class SourceStackLauncherTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        scripts = self.root / "scripts/cloud"
        scripts.mkdir(parents=True)
        for name in (
            "invoke-openjibo-self-hosted-stack.sh",
            "initialize-openjibo-compose-env.sh",
            "Invoke-OpenJiboSelfHostedStack.ps1",
            "Initialize-OpenJiboComposeEnv.ps1",
        ):
            shutil.copyfile(SOURCE / "scripts/cloud" / name, scripts / name)
        shutil.copyfile(SOURCE / ".env.example", self.root / ".env.example")
        (self.root / "docker_probe.py").write_text(
            "import json, os, sys\n"
            "with open('docker-calls.jsonl', 'a', encoding='utf-8') as log:\n"
            "    log.write(json.dumps({'args': sys.argv[1:], 'image': os.environ['OPENJIBO_RUNTIME_IMAGE']}) + '\\n')\n"
            "sys.exit(1 if sys.argv[1:3] == os.environ.get('COMPOSE_TEST_FAIL', '').split() else 0)\n",
            encoding="utf-8",
        )
        (self.root / "docker.cmd").write_text(
            '@"%COMPOSE_TEST_PYTHON%" "%~dp0docker_probe.py" %*\n', encoding="utf-8"
        )
        docker = self.root / "docker"
        docker.write_bytes(b'#!/bin/sh\nexec "$COMPOSE_TEST_PYTHON" "$(dirname "$0")/docker_probe.py" "$@"\n')
        docker.chmod(0o755)

    def exercise(self, launcher, migrate, skip, image, tag):
        log = self.root / "docker-calls.jsonl"
        cases = [
            ("registry tag", [tag, "registry.example/openjibo:trial"], "validation", [], None),
            ("tag and digest", [tag, REHEARSAL_TAG, image, IMAGE], "validation", [], None),
            ("source", [migrate], "", [CONFIG, BUILD, UP + ["postgres", "migrate", "api"]], DEFAULT_SOURCE_IMAGE),
            ("repeat", [skip], "", [CONFIG, INSPECT, UP + ["postgres", "api"]], DEFAULT_SOURCE_IMAGE),
            ("missing image", [skip], "image inspect", [CONFIG, INSPECT], DEFAULT_SOURCE_IMAGE),
            ("invalid config", [], "compose config", [CONFIG], DEFAULT_SOURCE_IMAGE),
            ("build failure", [], "compose build", [CONFIG, BUILD], DEFAULT_SOURCE_IMAGE),
            ("digest", [image, IMAGE], "", [CONFIG, UP + ["--pull", "missing", "postgres", "api"]], IMAGE),
            ("isolated build", [tag, REHEARSAL_TAG, migrate], "",
             [CONFIG, BUILD, UP + ["postgres", "migrate", "api"]], REHEARSAL_IMAGE),
            ("isolated repeat", [tag, REHEARSAL_TAG, skip], "",
             [CONFIG, ["image", "inspect", REHEARSAL_IMAGE], UP + ["postgres", "api"]], REHEARSAL_IMAGE),
            ("missing local tag", [tag, REHEARSAL_TAG, skip], "image inspect",
             [CONFIG, ["image", "inspect", REHEARSAL_IMAGE]], REHEARSAL_IMAGE),
        ]
        for name, args, failure, calls, expected_image in cases:
            with self.subTest(scenario=name):
                log.unlink(missing_ok=True)
                environ = {
                    **os.environ,
                    "PATH": str(self.root) + os.pathsep + os.environ["PATH"],
                    "COMPOSE_TEST_PYTHON": sys.executable,
                    "COMPOSE_TEST_FAIL": failure,
                    "OPENJIBO_POSTGRES_PASSWORD": "launcher-fixture-only",
                    "OPENJIBO_RUNTIME_IMAGE": "inherited-unrelated-reference",
                }
                result = subprocess.run(launcher + args, cwd=self.root, env=environ,
                                        capture_output=True, text=True, timeout=30)
                self.assertEqual(result.returncode == 0, not failure, result.stdout + result.stderr)
                if failure == "validation":
                    self.assertFalse(log.exists())
                    self.assertFalse((self.root / ".env").exists())
                else:
                    records = [json.loads(line) for line in log.read_text().splitlines()]
                    self.assertEqual(records, [{"args": call, "image": expected_image} for call in calls])

    def test_bash_source_and_digest_start(self):
        bash = shutil.which("bash")
        if os.name == "nt":
            bash = Path(os.environ.get("ProgramFiles", "C:/Program Files")) / "Git/bin/bash.exe"
        if not bash or not Path(bash).is_file():
            self.skipTest("Bash unavailable")
        self.exercise([str(bash), "scripts/cloud/invoke-openjibo-self-hosted-stack.sh"],
                      "--run-migration", "--skip-build", "--image", "--source-tag")

    def test_powershell_source_and_digest_start(self):
        pwsh = shutil.which("pwsh")
        if not pwsh:
            self.skipTest("PowerShell unavailable")
        self.exercise([pwsh, "-NoProfile", "-File", "scripts/cloud/Invoke-OpenJiboSelfHostedStack.ps1"],
                      "-RunMigration", "-SkipBuild", "-Image", "-SourceTag")
