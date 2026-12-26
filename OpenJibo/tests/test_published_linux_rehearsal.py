import importlib.util
import json
import os
from pathlib import Path
import stat
import subprocess
import tempfile
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[1] / "scripts/cloud/rehearse-published-linux-starter.py"
SPEC = importlib.util.spec_from_file_location("rehearsal", SCRIPT)
rehearsal = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(rehearsal)


class RestoreTests(unittest.TestCase):
    def test_target_probe_matches_the_dedicated_bridge_address(self):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch)

            def checker(script, operation, *args):
                self.assertEqual(script.name, "check_self_hosted_readiness.py")
                for flag in ("--live-origin", "--target-origin"):
                    self.assertEqual(args[args.index(flag) + 1], "http://172.20.0.4:8080")
                output = args[args.index("--output") + 1]
                output.mkdir()
                (output / "proof.json").write_text(json.dumps({
                    "autoModPlanChecked": True, "targetContractChecked": True, "targetTransferVerified": True,
                    "robotAcceptanceVerified": False, "readyForApply": False}))

            with patch.object(rehearsal, "run", side_effect=[b"fixture-container", b"172.20.0.4"]), \
                    patch.object(rehearsal, "python", side_effect=checker):
                rehearsal.verify_conversion_target([], root, root / "conversion_plan.py", "f" * 40)

    def test_attested_backup_error_receipt_keeps_private_stderr_out(self):
        failure = subprocess.CompletedProcess([], 2, b'{"ok":false,"error":"Backup refused"}', b"private stderr")
        with patch.object(rehearsal.subprocess, "run", return_value=failure), \
                self.assertRaisesRegex(ValueError, "^Capture failed .exit 2.: Backup refused$"):
            rehearsal.run(["backup"], "Capture", backup_diagnostic=True)

    def test_inventory_uses_the_docker_resource_commands(self):
        with patch.object(rehearsal, "run", return_value=b"") as run:
            for resource, command in (("containers", ["ps", "-aq"]), ("volumes", ["volume", "ls", "-q"]),
                                      ("networks", ["network", "ls", "-q"])):
                self.assertEqual(rehearsal.resources("openjibo-check", resource), set())
                self.assertEqual(run.call_args.args[0], ["docker", *command, "--filter",
                                                        "label=com.docker.compose.project=openjibo-check"])

    def test_uses_separate_stack_and_preserves_binary_streams(self):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch)
            source, backup, target = (root / name for name in ("source", "backup", "recovery"))
            (source / "scripts/cloud/postgres-init").mkdir(parents=True)
            (source / "scripts/cloud/postgres-init/01-create-databases.sh").write_bytes(b"fixture")
            (source / "docker-compose.yml").write_bytes(b"fixture")
            (source / "preview-launch.compose.yaml").write_text('ports: ["127.0.0.1:19987:8080"]\n')
            backup.mkdir()
            env = b"FIXTURE=retained\n"
            (backup / "configuration.env").write_bytes(env)
            streams = (b"\x00state", b"\x00memory", b"\x00volume")
            for name, data in zip(("state.dump", "memory.dump", "api-data.tar"), streams):
                (backup / name).write_bytes(data)
            binaries = []
            operations = []

            def run(args, operation, *, stdin=None):
                self.assertEqual(args[args.index("-p") + 1], "openjibo-restore-fixture")
                operations.append(operation)
                if operation in ("Start the new recovery database", "Start the recovered preview"):
                    self.assertIn("--no-recreate", args)
                if stdin:
                    binaries.append(stdin.read())
                return b""

            stack = rehearsal.compose(target, "openjibo-restore-fixture")
            source_stack = rehearsal.compose(source, "openjibo-source-fixture")

            def verify_isolation(original, recovery):
                self.assertEqual((original, recovery), (source_stack, stack))
                operations.append("Verify distinct mounts")

            with patch.object(rehearsal, "run", side_effect=run), \
                    patch.object(rehearsal, "query", return_value=b"t") as query, \
                    patch.object(rehearsal, "health") as health, \
                    patch.object(rehearsal, "verify_markers") as markers, \
                    patch.object(rehearsal, "verify_separate_volumes", side_effect=verify_isolation):
                rehearsal.restore(source, target, backup, source_stack, stack, 19988, env)
            self.assertEqual(operations[:3], ["Create stopped recovery containers",
                                             "Verify distinct mounts", "Start the new recovery database"])
            self.assertEqual(operations[-5:], ["Write a distinct recovery volume marker",
                                              "Stop both recovery services", "Restart the recovered database",
                                              "Replace the recovered API", "Verify distinct mounts"])
            self.assertEqual([call.args[1] for call in query.call_args_list[-2:]], list(rehearsal.DATABASES))
            self.assertTrue(all("openjibo-recovered-installation" in call.args[2]
                                for call in query.call_args_list[-2:]))
            self.assertEqual(tuple(binaries), streams)
            self.assertEqual((target / ".env").read_bytes(), env)
            self.assertIn("127.0.0.1:19988:8080", (target / "preview-launch.compose.yaml").read_text())
            if os.name == "posix":
                init = target / "scripts/cloud/postgres-init"
                self.assertEqual(stat.S_IMODE(init.stat().st_mode), 0o755)
                self.assertEqual(stat.S_IMODE((init / "01-create-databases.sh").stat().st_mode), 0o755)
            self.assertEqual(health.call_count, 2)
            self.assertEqual(markers.call_args_list[0].args, (stack,))
            self.assertEqual(markers.call_args_list[1].args, (stack, rehearsal.RECOVERY_MARKER))

    def test_shared_mount_refuses_restore_before_database_start(self):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch)
            source = root / "source"
            (source / "scripts/cloud/postgres-init").mkdir(parents=True)
            (source / "scripts/cloud/postgres-init/01-create-databases.sh").write_bytes(b"fixture")
            (source / "docker-compose.yml").write_bytes(b"fixture")
            (source / "preview-launch.compose.yaml").write_text('ports: ["127.0.0.1:19987:8080"]\n')
            backup = root / "backup"
            backup.mkdir()
            env = b"FIXTURE=retained\n"
            (backup / "configuration.env").write_bytes(env)
            stack = rehearsal.compose(root / "recovery", "recovery-fixture")
            with patch.object(rehearsal, "run") as run, \
                    patch.object(rehearsal, "attached_data_volumes",
                                 side_effect=[{"shared", "original"}, {"shared", "recovered"}]), \
                    self.assertRaisesRegex(ValueError, "reuse a source data volume"):
                rehearsal.restore(source, root / "recovery", backup, ["original"], stack, 19988, env)
            run.assert_called_once_with(stack + ["create", "--no-build", "postgres", "api"],
                                        "Create stopped recovery containers")

    def test_volume_identity_uses_the_actual_mounted_named_volumes(self):
        pg, api = b"a" * 64, b"b" * 64
        pg_mount = {"Destination": "/var/lib/postgresql/data", "Type": "volume", "Name": "fixture-db"}
        api_mount = {"Destination": "/data", "Type": "volume", "Name": "fixture-api"}
        with patch.object(rehearsal, "run", side_effect=[
                pg, json.dumps([pg_mount]).encode(), api, json.dumps([api_mount]).encode()]) as run:
            self.assertEqual(rehearsal.attached_data_volumes(["fixture"]), {"fixture-db", "fixture-api"})
        self.assertEqual(run.call_args_list[0].args[0], ["fixture", "ps", "--all", "--quiet", "postgres"])
        self.assertEqual(run.call_args_list[1].args[0], ["docker", "inspect", "--format",
                                                        "{{json .Mounts}}", pg.decode()])
        with patch.object(rehearsal, "run", side_effect=[
                pg, json.dumps([{**pg_mount, "Type": "bind"}]).encode()]), \
                self.assertRaisesRegex(ValueError, "one named data volume"):
            rehearsal.attached_data_volumes(["fixture"])

    def test_recovery_refuses_different_environment_before_docker(self):
        with tempfile.TemporaryDirectory() as scratch:
            root = Path(scratch)
            backup = root / "backup"
            backup.mkdir()
            (backup / "configuration.env").write_bytes(b"different")
            with patch.object(rehearsal, "run") as run, self.assertRaisesRegex(ValueError, "differs"):
                rehearsal.restore(root, root / "new", backup, [], [], 19988, b"original")
            run.assert_not_called()


if __name__ == "__main__":
    unittest.main()
