"""Mocked fresh-launch contracts; no Docker resources are created by these tests."""
import copy
import contextlib
import io
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch, MagicMock
import zipfile

ROOT = Path(__file__).resolve().parents[2]


def load(name, path):
    spec = importlib.util.spec_from_file_location(name, path)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


launcher = load("preview_launcher", ROOT / "OpenJibo/scripts/cloud/launch-published-starter.py")
builder = load("launcher_fixture_builder", ROOT / "OpenJibo/scripts/cloud/prepare-openjibo-starter-bundle.py")
REPORT = {"preflight_passed": True, "issues": [], "compose_version": "5.5.1",
          "docker_server": {"architecture": "x86_64", "memory_total_bytes": 8 * 1024**3},
          "host": {"memory_available_bytes": 4 * 1024**3}}


LINUX_SOCKET = "unix:///var/run/docker.sock"
WINDOWS_PIPE = "npipe:////./pipe/dockerDesktopLinuxEngine"


class LauncherTests(unittest.TestCase):
    def test_privacy_exact_manifests_preserve_explicit_avx2_host_gate(self):
        for profile in ('portable', 'avx2'):
            image = launcher.PRIVACY_AVX2_IMAGE if profile == 'avx2' else launcher.PRIVACY_IMAGE
            archive = self.base / ('privacy-' + profile + '.zip')
            archive.write_bytes((ROOT / 'OpenJibo/tests/fixtures/published-starters' /
                                 'runtime-preview-41768412801' / f'starter-{profile}-preview.zip').read_bytes())
            self.target = self.base / ('privacy-' + profile)
            with zipfile.ZipFile(archive) as source:
                source.extractall(self.target)
            raw = (self.target / 'MANIFEST.json').read_bytes()
            expected = launcher.PRIVACY_AVX2_MANIFEST_SHA256 if profile == 'avx2' else launcher.PRIVACY_MANIFEST_SHA256
            self.assertEqual(hashlib.sha256(raw).hexdigest(), expected)
            with patch.object(launcher, 'check_avx2_daemon') as gate:
                _, report, _ = self.check_with()
            self.assertEqual(report['version'], 'runtime-preview-41768412801')
            self.assertEqual(report['runtime_image'], image)
            self.assertEqual(gate.call_count, 1 if profile == 'avx2' else 0)

    def test_portal_exact_manifests_preserve_explicit_avx2_host_gate(self):
        for profile in ('portable', 'avx2'):
            image = launcher.PORTAL_AVX2_IMAGE if profile == 'avx2' else launcher.PORTAL_IMAGE
            archive = self.base / ('portal-' + profile + '.zip')
            archive.write_bytes((ROOT / 'OpenJibo/tests/fixtures/published-starters' /
                                 'runtime-preview-41757874916' / f'starter-{profile}-preview.zip').read_bytes())
            self.target = self.base / ('portal-' + profile)
            with zipfile.ZipFile(archive) as source:
                source.extractall(self.target)
            raw = (self.target / 'MANIFEST.json').read_bytes()
            expected = launcher.PORTAL_AVX2_MANIFEST_SHA256 if profile == 'avx2' else launcher.PORTAL_MANIFEST_SHA256
            self.assertEqual(hashlib.sha256(raw).hexdigest(), expected)
            with patch.object(launcher, 'check_avx2_daemon') as gate:
                _, report, _ = self.check_with()
            self.assertEqual(report['version'], 'runtime-preview-41757874916')
            self.assertEqual(report['runtime_image'], image)
            self.assertEqual(gate.call_count, 1 if profile == 'avx2' else 0)

    def test_durable_exact_manifests_preserve_explicit_avx2_host_gate(self):
        for profile in ('portable', 'avx2'):
            image = launcher.DURABLE_AVX2_IMAGE if profile == 'avx2' else launcher.DURABLE_IMAGE
            archive = self.base / ('durable-' + profile + '.zip')
            archive.write_bytes((ROOT / 'OpenJibo/tests/fixtures/published-starters' /
                                 'runtime-preview-41729015780' / f'starter-{profile}-preview.zip').read_bytes())
            self.target = self.base / ('durable-' + profile)
            with zipfile.ZipFile(archive) as source:
                source.extractall(self.target)
            raw = (self.target / 'MANIFEST.json').read_bytes()
            expected = launcher.DURABLE_AVX2_MANIFEST_SHA256 if profile == 'avx2' else launcher.DURABLE_MANIFEST_SHA256
            self.assertEqual(hashlib.sha256(raw).hexdigest(), expected)
            with patch.object(launcher, 'check_avx2_daemon') as gate:
                _, report, _ = self.check_with()
            self.assertEqual(report['version'], 'runtime-preview-41729015780')
            self.assertEqual(report['runtime_image'], image)
            self.assertEqual(gate.call_count, 1 if profile == 'avx2' else 0)

    def test_guarded_profiles_preserve_avx2_launch_gate(self):
        for profile in ('portable', 'avx2'):
            image = launcher.GUARDED_AVX2_IMAGE if profile == 'avx2' else launcher.GUARDED_IMAGE
            archive = self.base / (profile + '.zip')
            builder.write_bundle(ROOT, image, archive, cpu_profile=profile)
            self.target = self.base / profile
            with zipfile.ZipFile(archive) as source:
                source.extractall(self.target)
            raw = (self.target / 'MANIFEST.json').read_bytes()
            name = 'GUARDED_AVX2_MANIFEST_SHA256' if profile == 'avx2' else 'GUARDED_MANIFEST_SHA256'
            with patch.object(launcher, name, hashlib.sha256(raw).hexdigest()), patch.object(launcher, 'check_avx2_daemon') as gate:
                _, report, _ = self.check_with()
                self.assertEqual(report['runtime_image'], image)
                self.assertEqual(report['version'], 'runtime-preview-38165346370')
                self.assertEqual(gate.call_count, 1 if profile == 'avx2' else 0)

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.base = Path(temp.name)
        archive = self.base / "fixture.zip"
        builder.write_bundle(ROOT, launcher.IMAGE, archive)
        self.target = self.base / "prepared"
        with zipfile.ZipFile(archive) as source:
            source.extractall(self.target)
        digest = hashlib.sha256((self.target / "MANIFEST.json").read_bytes()).hexdigest()
        self.addCleanup(patch.stopall)
        patch.object(launcher, "MANIFEST_SHA256", digest).start()

    def test_windows_portable_read_only_check_is_supported(self):
        with patch.object(launcher.platform, "system", return_value="Windows"), \
             patch.object(launcher.platform, "machine", return_value="AMD64"), \
             patch.object(launcher.shutil, "which", return_value="tool.exe"), \
             patch.object(launcher, "collect_preflight", return_value=REPORT), \
             patch.object(launcher.shutil, "disk_usage", return_value=MagicMock(free=10 * 1024**3)), \
             patch.object(launcher, "run", side_effect=lambda args, env: WINDOWS_PIPE if "context" in args else ""), \
             patch.object(launcher.socket, "socket"):
            _, result, pinned = launcher.check(self.target, "openjibo-windows-test", 19997, ["docker"], {})
        self.assertEqual(pinned, ["docker", "--host", WINDOWS_PIPE])
        self.assertFalse(result["docker_started"])
        self.assertFalse((self.target / ".env").exists())
        self.assertFalse((self.target / ".preview-launch.lock").exists())

    def test_windows_explicit_start_uses_shipped_powershell_initializer(self):
        calls = []
        def command(args, env, timeout=15):
            calls.append((args, env))
            if args[0] == "powershell.exe":
                self.assertIn("Initialize-OpenJiboComposeEnv.ps1", str(args))
                self.assertRegex(env["OPENJIBO_POSTGRES_PASSWORD"], r"^[0-9a-f]{64}$")
                (self.target / ".env").write_text("windows-private-environment")
            return ""
        with patch.object(launcher.platform, "system", return_value="Windows"), \
             patch.object(launcher, "check", return_value=(self.target, {}, ["docker", "--host", WINDOWS_PIPE])), \
             patch.object(launcher, "run", side_effect=command), \
             patch.object(launcher, "wait_health"):
            result = launcher.start(self.target, "openjibo-windows-test", 19997, ["docker"], {})
        self.assertTrue(result["health_passed"])
        self.assertEqual(calls[0][0][0], "powershell.exe")
        self.assertEqual(calls[1][0][-4:], ["--profile", "self-hosted", "config", "--quiet"])
        self.assertIn("127.0.0.1:19997:8080", (self.target / "preview-launch.compose.yaml").read_text())
        self.assertIn("--no-build", calls[-1][0])
        self.assertNotIn("OPENJIBO_POSTGRES_PASSWORD", calls[-1][1])

    def test_windows_preflight_requires_linux_docker_desktop(self):
        good = {"OSType": "linux", "Architecture": "x86_64", "OperatingSystem": "Docker Desktop", "MemTotal": 8 * 1024**3}
        for updates in ({}, {"OSType": "windows"}, {"OperatingSystem": "Other Linux"}):
            with self.subTest(updates=updates), \
                 patch.object(launcher, "windows_memory_available", return_value=2 * 1024**3), \
                 patch.object(launcher, "run", side_effect=[json.dumps({**good, **updates}), "5.6.0"]):
                result = launcher.windows_preflight(["docker", "--host", WINDOWS_PIPE], {})
                self.assertEqual(result["preflight_passed"], not updates)
                self.assertEqual(result["host"]["memory_available_bytes"], 2 * 1024**3)

    def test_remote_context_is_refused_before_daemon_queries_or_writes(self):
        for system, endpoint in (("Linux", "ssh://another-machine"), ("Linux", "tcp://another-machine:2376"),
                                 ("Windows", "npipe:////another-machine/pipe/docker_engine")):
            with self.subTest(system=system, endpoint=endpoint), \
                 patch.object(launcher.platform, "system", return_value=system), \
                 patch.object(launcher.platform, "machine", return_value="x86_64"), \
                 patch.object(launcher.shutil, "which", return_value="tool"), \
                 patch.object(launcher, "collect_preflight") as preflight, \
                 patch.object(launcher, "run", return_value=endpoint) as command:
                with self.assertRaisesRegex(launcher.LaunchCheckError, "local Docker context"):
                    launcher.start(self.target, "openjibo-remote-refusal", 19997, ["docker"], {})
                preflight.assert_not_called()
                command.assert_called_once_with(["docker", "context", "inspect", "--format",
                                                 "{{.Endpoints.docker.Host}}"], {})
            for name in (".env", ".preview-launch.lock", "preview-launch.compose.yaml"):
                self.assertFalse((self.target / name).exists())


    def test_lifecycle_stops_only_verified_full_ids_and_preserves_the_environment(self):
        project, port = "openjibo-lifecycle", 19997
        environment = self.target / ".env"
        environment.write_text("private")
        (self.target / ".preview-launch.lock").write_text("Original launch")
        override = self.target / "preview-launch.compose.yaml"
        override.write_text(launcher.preview_override(port))
        config = ",".join(str(self.target / name) for name in ("docker-compose.yml", override.name))
        identifier = "a" * 64
        state = {identifier: [identifier, True, launcher.IMAGE, project, "api", "False",
                              str(self.target), config, "running", 0, None, None]}
        stopped = []

        def docker(args, env, timeout=15):
            if args[1:3] == ["context", "inspect"]:
                return "unix:///var/run/docker.sock"
            self.assertEqual(args[:3], ["docker", "--host", "unix:///var/run/docker.sock"])
            if args[3] == "info":
                return "linux/Ubuntu"
            if args[3] == "ps":
                self.assertIn(f"label=com.docker.compose.project={project}", args)
                return "\n".join(state)
            if args[3] == "inspect":
                return "\n".join(json.dumps(row) for row in state.values())
            self.assertEqual(args[3:], ["stop", "--time", "45", identifier])
            state[identifier][1] = False
            state[identifier][8] = "exited"
            stopped.append(identifier)
            return identifier

        with patch.object(launcher.platform, "system", return_value="Linux"), \
             patch.object(launcher, "run", side_effect=docker):
            status = launcher.preview_lifecycle(self.target, project, port, ["docker"], {})
            self.assertEqual(status["services"], {"api": {"running": True}})
            self.assertFalse(status["stopped"])
            self.assertEqual(stopped, [])
            with self.assertRaisesRegex(launcher.LaunchCheckError, "original preview port"):
                launcher.preview_lifecycle(self.target, project, port + 1, ["docker"], {}, stop=True)
            state[identifier][5] = "True"
            with self.assertRaisesRegex(launcher.LaunchCheckError, "identity differs"):
                launcher.preview_lifecycle(self.target, project, port, ["docker"], {}, stop=True)
            state[identifier][5] = "False"
            state[identifier][6] = str(self.base / "other-install")
            with self.assertRaisesRegex(launcher.LaunchCheckError, "identity differs"):
                launcher.preview_lifecycle(self.target, project, port, ["docker"], {}, stop=True)
            self.assertEqual(stopped, [])
            state[identifier][6] = str(self.target)
            for _ in range(2):
                result = launcher.preview_lifecycle(self.target, project, port, ["docker"], {}, stop=True)
                self.assertTrue(result["stopped"])
                self.assertEqual(result["services"], {"api": {"running": False}})
            self.assertEqual(launcher.preview_lifecycle(self.target, project, port, ["docker"], {}), result)
            self.assertEqual(stopped, [identifier])
            state.clear()
            with self.assertRaisesRegex(launcher.LaunchCheckError, "No containers match"):
                launcher.preview_lifecycle(self.target, project, port, ["docker"], {}, stop=True)
        self.assertEqual(environment.read_text(), "private")

    def test_resume_starts_database_then_api_after_health_and_never_replays_migration(self):
        entry = launcher.PreviewContainer
        bindings = [{"HostIp": "127.0.0.1", "HostPort": "19997"}]
        initial = {"api": entry("a" * 64, False, "exited", 0, None, bindings),
                   "migrate": entry("b" * 64, False, "exited", 0, None, None),
                   "postgres": entry("c" * 64, False, "exited", 0, None, None)}
        calls = []
        def command(args, env, timeout=15):
            calls.append(args)

        def health(port):
            self.assertEqual(port, 19997)
            self.assertEqual(calls, [["docker", "start", initial["postgres"].id],
                                     ["docker", "start", initial["api"].id]])

        starting = {**initial, "postgres": initial["postgres"]._replace(running=True, status="running", health="starting")}
        ready = {**starting, "postgres": starting["postgres"]._replace(health="healthy")}
        running = {**ready, "api": ready["api"]._replace(running=True, status="running")}
        readback = MagicMock(side_effect=[starting, ready, running])
        with patch.object(launcher, "run", side_effect=command), \
             patch.object(launcher, "wait_health", side_effect=health), patch.object(launcher.time, "sleep"):
            self.assertEqual(launcher.resume_preview(["docker"], {}, 19997, initial, readback), running)
        calls.clear()
        with patch.object(launcher, "run", side_effect=command), patch.object(launcher, "wait_health") as probe:
            readback = MagicMock(return_value=running)
            self.assertEqual(launcher.resume_preview(["docker"], {}, 19997, running, readback), running)
            probe.assert_called_once_with(19997)
        self.assertEqual(calls, [])

        for invalid in ({**initial, "migrate": initial["migrate"]._replace(exit_code=1)},
                        {**initial, "migrate": initial["migrate"]._replace(status="created")},
                        {**initial, "api": initial["api"]._replace(api_bindings=[
                            {"HostIp": "0.0.0.0", "HostPort": "19997"}])}):
            with self.subTest(invalid=invalid), patch.object(launcher, "run") as docker:
                with self.assertRaises(launcher.LaunchCheckError):
                    launcher.resume_preview(["docker"], {}, 19997, invalid, MagicMock())
                docker.assert_not_called()

        with patch.object(launcher, "run") as docker, patch.object(launcher, "wait_health") as probe, \
             patch.object(launcher.time, "monotonic", side_effect=[0, 60]):
            with self.assertRaisesRegex(launcher.LaunchCheckError, "Database readiness"):
                launcher.resume_preview(["docker"], {}, 19997, initial, MagicMock(return_value=starting))
            docker.assert_called_once_with(["docker", "start", initial["postgres"].id], {}, timeout=60)
            probe.assert_not_called()

        with patch.object(launcher, "run") as docker, patch.object(launcher, "wait_health") as probe:
            concurrent = {**ready, "migrate": initial["migrate"]._replace(running=True, status="running")}
            with self.assertRaisesRegex(launcher.LaunchCheckError, "migration state changed"):
                launcher.resume_preview(["docker"], {}, 19997, initial, MagicMock(return_value=concurrent))
            docker.assert_called_once_with(["docker", "start", initial["postgres"].id], {}, timeout=60)
            probe.assert_not_called()

    def test_windows_avx2_refused_before_any_initialization(self):
        archive = ROOT / "OpenJibo/tests/fixtures/published-starters/runtime-preview-41768412801/starter-avx2-preview.zip"
        target = self.base / "windows-avx2"
        with zipfile.ZipFile(archive) as source:
            source.extractall(target)
        with patch.object(launcher.platform, "system", return_value="Windows"), \
             patch.object(launcher.platform, "machine", return_value="AMD64"), \
             patch.object(launcher, "run") as command:
            with self.assertRaisesRegex(ValueError, "AVX2 requires"):
                launcher.check(target, "openjibo-windows-avx2", 19997, ["docker"], {}, True)
        command.assert_not_called()
        self.assertFalse((target / ".env").exists())
        self.assertFalse((target / ".preview-launch.lock").exists())

    def test_windows_avx2_check_defers_probe_and_start_requires_it_before_writes(self):
        archive = ROOT / "OpenJibo/tests/fixtures/published-starters/runtime-preview-41768412801/starter-avx2-preview.zip"
        target = self.base / "desktop-avx2"
        with zipfile.ZipFile(archive) as source:
            source.extractall(target)
        args = (target, "openjibo-windows-avx2", 19997, ["docker"], {})
        with patch.object(launcher.platform, "system", return_value="Windows"), \
             patch.object(launcher.platform, "machine", return_value="AMD64"), \
             patch.object(launcher.shutil, "which", return_value="tool.exe"), \
             patch.object(launcher.shutil, "disk_usage", return_value=MagicMock(free=10 * 1024**3)), \
             patch.object(launcher, "collect_preflight", return_value=REPORT), \
             patch.object(launcher, "run", side_effect=lambda cmd, env: WINDOWS_PIPE if "context" in cmd else ""), \
             patch.object(launcher.socket, "socket"), \
             patch.object(launcher, "probe_desktop_avx2", side_effect=launcher.LaunchCheckError("missing flags")) as probe:
            _, result, _ = launcher.check(*args, avx2_docker_desktop=True)
            probe.assert_not_called()
            self.assertFalse(result["docker_started"])
            self.assertEqual(result["avx2_cpu_probe"], "required-before-start")
            with self.assertRaisesRegex(launcher.LaunchCheckError, "missing flags"):
                launcher.start(*args, avx2_docker_desktop=True)
            probe.assert_called_once_with(["docker", "--host", WINDOWS_PIPE], {})
        for name in (".env", ".preview-launch.lock", "preview-launch.compose.yaml"):
            self.assertFalse((target / name).exists())

    def test_windows_avx2_rejects_other_release_and_local_pipe(self):
        with self.assertRaisesRegex(launcher.LaunchCheckError, "runtime-preview-41768412801"):
            launcher.check_desktop_avx2_selection(launcher.PORTAL_AVX2_IMAGE, WINDOWS_PIPE)
        with self.assertRaisesRegex(launcher.LaunchCheckError, "engine pipe"):
            launcher.check_desktop_avx2_selection(launcher.PRIVACY_AVX2_IMAGE, "npipe:////./pipe/other")

    def test_windows_avx2_resume_requires_fresh_successful_probe(self):
        port = 19997
        (self.target / "preview-launch.compose.yaml").write_text(launcher.preview_override(port))
        container = launcher.PreviewContainer("a" * 64, False, "exited", 0, None, None)
        args = (self.target, "openjibo-windows-avx2", port, ["docker"], {})
        with patch.object(launcher, "checked_files", return_value=self.target), \
             patch.object(launcher, "manifest_identity", return_value=("runtime-preview-41768412801", launcher.PRIVACY_AVX2_IMAGE)), \
             patch.object(launcher.platform, "system", return_value="Windows"), \
             patch.object(launcher.platform, "machine", return_value="AMD64"), \
             patch.object(launcher, "local_docker_endpoint", return_value=WINDOWS_PIPE), \
             patch.object(launcher, "run", side_effect=lambda cmd, env:
                          "x86_64" if "{{.Architecture}}" in cmd else "linux/Docker Desktop"), \
             patch.object(launcher, "preview_containers", return_value={"api": container}), \
             patch.object(launcher, "probe_desktop_avx2", side_effect=launcher.LaunchCheckError("missing flags")) as probe, \
             patch.object(launcher, "resume_preview") as resume:
            with self.assertRaisesRegex(launcher.LaunchCheckError, "requires --avx2-docker-desktop"):
                launcher.preview_lifecycle(*args, resume=True)
            probe.assert_not_called()
            with self.assertRaisesRegex(launcher.LaunchCheckError, "missing flags"):
                launcher.preview_lifecycle(*args, resume=True, avx2_docker_desktop=True)
            probe.assert_called_once_with(["docker", "--host", WINDOWS_PIPE], {})
            resume.assert_not_called()

    def test_unqualified_host_profiles_refuse_before_docker_or_initialization(self):
        for system, machine in (("Darwin", "x86_64"), ("Darwin", "arm64"),
                                ("Linux", "aarch64"), ("Windows", "ARM64")):
            with self.subTest(system=system, machine=machine), \
                 patch.object(launcher.platform, "system", return_value=system), \
                 patch.object(launcher.platform, "machine", return_value=machine), \
                 patch.object(launcher, "run") as command:
                with self.assertRaisesRegex(launcher.LaunchCheckError, "requires native x86_64"):
                    launcher.check(self.target, "openjibo-host-refusal", 19997, ["docker"], {})
                command.assert_not_called()
                self.assertFalse((self.target / ".env").exists())
                self.assertFalse((self.target / ".preview-launch.lock").exists())

    def test_cli_explains_resource_failure_and_redacts_untrusted_errors(self):
        for error, visible in ((launcher.LaunchCheckError("Need at least 3 GiB free"), True),
                               (ValueError("SECRET_OWNER_FAILURE_TEXT"), False)):
            output = io.StringIO()
            argv = ["launch", "--directory", str(self.target), "--project", "openjibo-check", "--port", "19997"]
            with self.subTest(error=type(error).__name__), \
                 patch.object(launcher.sys, "argv", argv), \
                 patch.object(launcher.os, "geteuid", return_value=1000, create=True), \
                 patch.object(launcher, "check", side_effect=error), \
                 patch.object(launcher, "run") as command, contextlib.redirect_stderr(output):
                self.assertEqual(launcher.main(), 1)
            self.assertEqual("3 GiB" in output.getvalue(), visible)
            self.assertNotIn("SECRET_OWNER_FAILURE_TEXT", output.getvalue())
            command.assert_not_called()
            self.assertFalse((self.target / ".env").exists())

    def test_project_and_port_parameters(self):
        for project, port in (("prod", 8084), ("openjibo-a;echo", 8084), ("openjibo-a", 80), ("openjibo-a", 65536)):
            with self.subTest(project=project, port=port), self.assertRaises(ValueError):
                launcher.parameters(project, port)

    def test_file_identity_and_existing_env(self):
        self.assertEqual(launcher.checked_files(self.target), self.target)
        (self.target / ".env").write_text("private")
        with self.assertRaises(ValueError):
            launcher.checked_files(self.target)

    def test_changed_payload_rejected(self):
        (self.target / "docker-compose.yml").write_text("services: {}")
        with self.assertRaises(ValueError):
            launcher.checked_files(self.target)

    def test_changed_manifest_rejected(self):
        (self.target / "MANIFEST.json").write_text("{}")
        with self.assertRaises(ValueError):
            launcher.checked_files(self.target)

    def test_signed_manifest_selects_new_image_without_changing_legacy(self):
        archive = self.base / "signed-fixture.zip"
        builder.write_bundle(ROOT, launcher.SIGNED_IMAGE, archive)
        self.target = self.base / "signed-prepared"
        with zipfile.ZipFile(archive) as source:
            source.extractall(self.target)
        raw = (self.target / "MANIFEST.json").read_bytes()
        with patch.object(launcher, "SIGNED_MANIFEST_SHA256", hashlib.sha256(raw).hexdigest()):
            self.assertEqual(launcher.checked_files(self.target), self.target)
            _, report, _ = self.check_with()
            self.assertEqual(report["version"], "runtime-preview-37540893708")
            self.assertEqual(report["runtime_image"], launcher.SIGNED_IMAGE)
            self.assertFalse(report["docker_started"])
        self.assertEqual(launcher.IMAGE, "ghcr.io/transcendent-software-llc/openjibo-runtime@sha256:08b3e27362f47373696158ec619d9ac21e44e7bcf5995bce049b6dbac70d970b")

    def test_signed_manifest_cannot_substitute_legacy_image(self):
        raw = (self.target / "MANIFEST.json").read_bytes()
        with patch.object(launcher, "MANIFEST_SHA256", "0" * 64), patch.object(launcher, "SIGNED_MANIFEST_SHA256", hashlib.sha256(raw).hexdigest()):
            with self.assertRaises(ValueError):
                launcher.checked_files(self.target)

    def test_audio_manifest_is_separate_and_immutable(self):
        archive = self.base / 'audio-fixture.zip'
        builder.write_bundle(ROOT, launcher.AUDIO_IMAGE, archive)
        self.target = self.base / 'audio-prepared'
        with zipfile.ZipFile(archive) as source:
            source.extractall(self.target)
        raw = (self.target / 'MANIFEST.json').read_bytes()
        with patch.object(launcher, 'AUDIO_MANIFEST_SHA256', hashlib.sha256(raw).hexdigest()):
            self.assertEqual(launcher.checked_files(self.target), self.target)
            _, report, _ = self.check_with()
            self.assertEqual(report['version'], 'runtime-preview-38139481435')
            self.assertEqual(report['runtime_image'], launcher.AUDIO_IMAGE)
        (self.target / 'MANIFEST.json').write_text('{}')
        with self.assertRaises(ValueError):
            launcher.checked_files(self.target)

    def test_avx2_manifest_requires_daemon_confirmation(self):
        archive = self.base / 'avx2.zip'
        builder.write_bundle(ROOT, launcher.AUDIO_AVX2_IMAGE, archive, cpu_profile='avx2')
        self.target = self.base / 'avx2-prepared'
        with zipfile.ZipFile(archive) as source:
            source.extractall(self.target)
        raw = (self.target / 'MANIFEST.json').read_bytes()
        with patch.object(launcher, 'AUDIO_AVX2_MANIFEST_SHA256', hashlib.sha256(raw).hexdigest()), patch.object(launcher, 'check_avx2_daemon', side_effect=ValueError('confirmation required')) as guard:
            with self.assertRaises(ValueError):
                self.check_with()
            guard.assert_called_once_with(LINUX_SOCKET, False)
        self.assertFalse((self.target / '.env').exists())

    def test_avx2_guard_rejects_remote_daemons_and_missing_cpu_flags(self):
        with self.assertRaises(ValueError):
            launcher.check_avx2_daemon(LINUX_SOCKET, False)
        for endpoint in ('tcp://remote:2376', 'ssh://remote', 'unix:///other.sock'):
            with self.assertRaises(ValueError):
                launcher.check_avx2_daemon(endpoint, True)
        flags = 'sse4_2 avx avx2 fma f16c bmi2'
        for cpuinfo, passed in ((f'processor : 0\nflags : {flags}\n', True), ('processor : 0\nflags : avx\n', False)):
            with patch.object(launcher.platform, 'system', return_value='Linux'), patch.object(launcher.platform, 'machine', return_value='x86_64'), patch.object(launcher.Path, 'read_text', return_value=cpuinfo):
                if passed:
                    launcher.check_avx2_daemon(LINUX_SOCKET, True)
                else:
                    with self.assertRaises(ValueError):
                        launcher.check_avx2_daemon(LINUX_SOCKET, True)

    @unittest.skipIf(sys.platform == "win32", "Native Linux symlink contract")
    def test_symlink_rejected(self):
        (self.target / "extra").symlink_to(self.base)
        with self.assertRaises(ValueError):
            launcher.checked_files(self.target)

    def check_with(self, report=REPORT, command_output="", socket_error=None):
        with patch.object(launcher.platform, "system", return_value="Linux"), \
             patch.object(launcher.platform, "machine", return_value="x86_64"), \
             patch.object(launcher.shutil, "which", return_value="/usr/bin/tool"), \
             patch.object(launcher, "collect_preflight", return_value=report), \
             patch.object(launcher.shutil, "disk_usage", return_value=MagicMock(free=10 * 1024**3)), \
             patch.object(launcher, "run", side_effect=lambda args, env: LINUX_SOCKET if "context" in args else command_output), \
             patch.object(launcher.socket, "socket") as socket:
            socket.return_value.__enter__.return_value.bind.side_effect = socket_error
            return launcher.check(self.target, "openjibo-launch-test", 8084, ["docker"], {})

    def test_check_is_read_only(self):
        _, report, _ = self.check_with()
        self.assertFalse(report["docker_started"])
        self.assertFalse((self.target / ".env").exists())
        self.assertFalse((self.target / ".preview-launch.lock").exists())

    def test_old_compose_and_bad_arch_refused(self):
        for field in ("compose", "architecture", "memory", "preflight"):
            report = copy.deepcopy(REPORT)
            if field == "compose":
                report["compose_version"] = "2.24.3"
            elif field == "architecture":
                report["docker_server"]["architecture"] = "aarch64"
            elif field == "memory":
                report["host"]["memory_available_bytes"] = 1
            else:
                report.update(preflight_passed=False, issues=["docker_info_command_failed"])
            with self.subTest(field=field), self.assertRaises(ValueError):
                self.check_with(report)

    def test_existing_resources_and_port_refused(self):
        with self.assertRaises(ValueError):
            self.check_with(command_output="existing-resource")
        with self.assertRaises(OSError):
            self.check_with(socket_error=OSError("port occupied"))

    def test_clean_environment(self):
        with patch.dict(os.environ, {"OPENJIBO_POSTGRES_PASSWORD": "secret", "COMPOSE_FILE": "other", "DOCKER_HOST": "remote", "PATH": "safe"}, clear=True):
            self.assertEqual(launcher.clean_environment(), {"PATH": "safe"})

    def test_explicit_start_generates_private_environment_and_pinned_compose(self):
        calls = []
        def command(args, env, timeout=15):
            calls.append((args, env))
            if args == ["docker", "context", "inspect", "--format", "{{.Endpoints.docker.Host}}"]:
                self.assertEqual(len(calls), 1)
                return LINUX_SOCKET
            if args[0] == "docker":
                self.assertEqual(args[:3], ["docker", "--host", LINUX_SOCKET])
            if args[0] == "bash":
                (self.target / ".env").write_text("generated-private-environment")
                self.assertRegex(env["OPENJIBO_POSTGRES_PASSWORD"], r"^[0-9a-f]{64}$")
            return ""
        with patch.object(launcher.platform, "system", return_value="Linux"), \
             patch.object(launcher.platform, "machine", return_value="x86_64"), \
             patch.object(launcher.shutil, "which", return_value="/usr/bin/tool"), \
             patch.object(launcher.shutil, "disk_usage", return_value=MagicMock(free=10 * 1024**3)), \
             patch.object(launcher.socket, "socket"), \
             patch.object(launcher, "collect_preflight", return_value=REPORT) as preflight, \
             patch.object(launcher, "run", side_effect=command), \
             patch.object(launcher, "wait_health") as health:
            result = launcher.start(self.target, "openjibo-launch-test", 8084, ["docker"], {})
        preflight.assert_called_once_with(["docker", "--host", LINUX_SOCKET], {}, LINUX_SOCKET)
        self.assertTrue(result["health_passed"])
        health.assert_called_once_with(8084)
        self.assertIn("127.0.0.1:8084:8080", (self.target / "preview-launch.compose.yaml").read_text())
        self.assertIn("--no-build", calls[-1][0])
        self.assertNotIn("OPENJIBO_POSTGRES_PASSWORD", calls[-1][1])
        if sys.platform != "win32":
            self.assertEqual((self.target / ".env").stat().st_mode & 0o777, 0o600)

    def test_failed_start_preserves_environment(self):
        def command(args, env, timeout=15):
            if args[0] == "bash":
                (self.target / ".env").write_text("preserved")
            else:
                raise ValueError("failure")
        with patch.object(launcher.platform, "system", return_value="Linux"), patch.object(launcher, "check", return_value=(self.target, {}, ["docker", "--host", LINUX_SOCKET])), patch.object(launcher, "run", side_effect=command):
            with self.assertRaises(ValueError):
                launcher.start(self.target, "openjibo-launch-test", 8084, ["docker"], {})
        self.assertEqual((self.target / ".env").read_text(), "preserved")
        self.assertTrue((self.target / ".preview-launch.lock").exists())


if __name__ == "__main__":
    unittest.main()
