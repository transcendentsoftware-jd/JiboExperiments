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
CONFIG = ["compose", "--profile", "self-hosted", "config", "--quiet"]
BUILD = ["compose", "build", "api"]
INSPECT = ["image", "inspect", "openjibo-cloud:self-hosted"]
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
            "    log.write(json.dumps(sys.argv[1:]) + '\\n')\n"
            "failure = os.environ.get('COMPOSE_TEST_FAIL', '').split()\n"
            "sys.exit(1 if failure and sys.argv[1 : 1 + len(failure)] == failure else 0)\n",
            encoding="utf-8",
        )
        (self.root / "docker.cmd").write_text(
            '@"%COMPOSE_TEST_PYTHON%" "%~dp0docker_probe.py" %*\n', encoding="utf-8"
        )
        docker = self.root / "docker"
        docker.write_bytes(b'#!/bin/sh\nexec "$COMPOSE_TEST_PYTHON" "$(dirname "$0")/docker_probe.py" "$@"\n')
        docker.chmod(0o755)

    def exercise(self, launcher, migrate, skip, image):
        log = self.root / "docker-calls.jsonl"
        cases = [
            ("source", [migrate], "", [CONFIG, BUILD, UP + ["postgres", "migrate", "api"]]),
            ("repeat", [skip], "", [CONFIG, INSPECT, UP + ["postgres", "api"]]),
            ("missing image", [skip], "image inspect", [CONFIG, INSPECT]),
            ("invalid config", [], "compose --profile self-hosted config", [CONFIG]),
            ("build failure", [], "compose build", [CONFIG, BUILD]),
            ("digest", [image, IMAGE], "", [CONFIG, UP + ["--pull", "missing", "postgres", "api"]]),
        ]
        for name, args, failure, calls in cases:
            with self.subTest(scenario=name):
                log.unlink(missing_ok=True)
                environ = {
                    **os.environ,
                    "PATH": str(self.root) + os.pathsep + os.environ["PATH"],
                    "COMPOSE_TEST_PYTHON": sys.executable,
                    "COMPOSE_TEST_FAIL": failure,
                    "OPENJIBO_POSTGRES_PASSWORD": "launcher-fixture-only",
                }
                result = subprocess.run(launcher + args, cwd=self.root, env=environ,
                                        capture_output=True, text=True, timeout=30)
                self.assertEqual(result.returncode == 0, not failure, result.stdout + result.stderr)
                self.assertEqual([json.loads(line) for line in log.read_text().splitlines()], calls)

    def test_bash_source_and_digest_start(self):
        bash = shutil.which("bash")
        if os.name == "nt":
            bash = Path(os.environ.get("ProgramFiles", "C:/Program Files")) / "Git/bin/bash.exe"
        if not bash or not Path(bash).is_file():
            self.skipTest("Bash unavailable")
        self.exercise([str(bash), "scripts/cloud/invoke-openjibo-self-hosted-stack.sh"],
                      "--run-migration", "--skip-build", "--image")

    def test_powershell_source_and_digest_start(self):
        pwsh = shutil.which("pwsh")
        if not pwsh:
            self.skipTest("PowerShell unavailable")
        self.exercise([pwsh, "-NoProfile", "-File", "scripts/cloud/Invoke-OpenJiboSelfHostedStack.ps1"],
                      "-RunMigration", "-SkipBuild", "-Image")
