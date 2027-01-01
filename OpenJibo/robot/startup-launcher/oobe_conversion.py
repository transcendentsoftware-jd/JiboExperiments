"""Apply or roll back the welcome adapter in a detached study filesystem tree."""

import argparse
import hashlib
import os
from pathlib import Path
import re
import stat
import tempfile


MAIN = Path("usr/local/bin/jibo-ssm/lib/main-process.js")
MODE = Path("var/jibo/mode.json")
CONFIG = Path("usr/local/etc/jibo-ssm/jibo-ssm-int-developer.json")
ADAPTER = Path("opt/jibo/openjibo-oobe")
SKILL = Path("opt/jibo/Skills/openjibo-welcome")
BASELINE = {
    MAIN: "5dcad186368b4034ae18d7a1276a3170dc721dccb4e7eb914d22c7df15305888",
    MODE: "eba308fe847adc94ed0511354e5ae803a226384840313c2f7dc148aa3ef5e427",
    CONFIG: "fe99fe3327493ff0c6e2dac564f4d94d4c9a05544df1f6382b8e0da01c55118f",
}
FACTORY_MODE_SHA256 = "b362f1a170dab4db8f5a71f2493409f549095fa74b45be04d8cd9374a9002119"
CONVERSION_MODE = b'{"mode": "int-developer"}'
SAVED_MODE = "original-mode.json"
ANCHOR = (
    b"        this.skillWindow.webContents.once('did-finish-load', () => {\r\n"
    b"            this.skillWindow.show();\r\n"
)
HOOK = (
    b"            try {\r\n"
    b"                require('/opt/jibo/openjibo-oobe/oobe-boot.js')\r\n"
    b"                    .startWelcome(function () { return this.skillWindow; }.bind(this));\r\n"
    b"            } catch (_) {\r\n"
    b"                console.error('[openjibo-oobe] hook unavailable');\r\n"
    b"            }\r\n"
)
BOOT_MARKER = re.compile(r"attempted-[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}")
SOURCE = Path(__file__).resolve().parent


def checked_path(path):
    if path.resolve() != path:
        raise ValueError(f"Unexpected symlink: {path}")
    return path


def read(path):
    checked_path(path)
    if not stat.S_ISREG(path.lstat().st_mode):
        raise ValueError(f"Expected a regular file: {path}")
    return path.read_bytes()


def verify_baseline(data, relative):
    if hashlib.sha256(data).hexdigest() != BASELINE[relative]:
        raise ValueError(f"Unsupported study baseline: {relative}")


def candidate_for(original):
    verify_baseline(original, MAIN)
    if original.count(ANCHOR) != 1:
        raise ValueError("Expected one stock SSM window anchor")
    return original.replace(ANCHOR, ANCHOR + HOOK, 1)


def content(path):
    data = path.read_bytes()
    return data if path.suffix == ".png" else data.replace(b"\r\n", b"\n")


def payloads(original):
    adapter = {
        name: content(SOURCE / name)
        for name in ("oobe-boot.js", "launcher.js", "ssm-readiness.js", "ssm-renderer-observer.js")
    }
    adapter.update({"original-main.js": original, "pending": b"openjibo-oobe-pending-v1\n"})
    skills = SOURCE.parent / "skills"
    welcome = {
        name: content(skills / folder / name)
        for folder, names in (
            ("openjibo-welcome", ("index.html", "package.json", "study_wifi_adapter.py",
                                  "wifi-setup.js", "wifi-form.js", "wifi-study-client.js", "wifi-welcome.js",
                                  "wifi-provisioning.js", "wifi-electron.js",
                                  "touch.css")),
            ("openjibo-startup", ("startup.js", "openjibo-hero.png")),
        )
        for name in names
    }
    # Reject a build whose observer would refuse to launch its staged skill.
    hashes = re.findall(rb"^    '([^']+)': '([0-9a-f]{64})',\s*$",
                        adapter["oobe-boot.js"], re.MULTILINE)
    expected = {name.encode(): hashlib.sha256(data).hexdigest().encode()
                for name, data in welcome.items()}
    if len(hashes) != len(expected) or dict(hashes) != expected:
        raise ValueError("Welcome payload does not match the boot observer hashes")
    return adapter, welcome


def sync_directory(path):
    if os.name == "posix":
        fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(fd)
        finally:
            os.close(fd)


def store(fd, data, mode, metadata=None):
    with os.fdopen(fd, "wb") as output:
        if os.name == "posix":
            if metadata is not None:
                os.fchown(output.fileno(), metadata.st_uid, metadata.st_gid)
                mode = stat.S_IMODE(metadata.st_mode)
            os.fchmod(output.fileno(), mode)
        output.write(data)
        output.flush()
        os.fsync(output.fileno())


def replace_file(path, data, metadata):
    fd, temporary = tempfile.mkstemp(dir=path.parent)
    try:
        store(fd, data, 0o600, metadata)
        os.replace(temporary, path)
        sync_directory(path.parent)
    finally:
        Path(temporary).unlink(missing_ok=True)
    if read(path) != data:
        raise ValueError(f"Conversion file readback failed: {path.name}")


def publish(directory, files, mode, metadata=None):
    with tempfile.TemporaryDirectory(dir=directory.parent) as scratch:
        staged = Path(scratch) / directory.name
        staged.mkdir(mode=mode)
        if os.name == "posix":
            staged.chmod(mode)
        for name, data in files.items():
            fd = os.open(staged / name, os.O_WRONLY | os.O_CREAT | os.O_EXCL, mode & 0o666)
            store(fd, data, mode & 0o666, metadata.get(name) if metadata else None)
        verify_directory(staged, files)
        sync_directory(staged)
        staged.rename(directory)
        sync_directory(directory.parent)


def verify_directory(directory, expected, *, state=False):
    checked_path(directory)
    missing = set(expected)
    if state:
        missing.remove("pending")
    for child in directory.iterdir():
        if child.name in expected and read(child) == expected[child.name]:
            missing.discard(child.name)
        elif not (state and BOOT_MARKER.fullmatch(child.name) and read(child) == b""):
            raise ValueError(f"Unexpected conversion file: {child}")
    if missing:
        raise ValueError(f"Incomplete conversion directory: {directory}")


def remove_directory(directory):
    # Retire the verified directory as a unit before deleting its files.
    with tempfile.TemporaryDirectory(dir=directory.parent) as scratch:
        retired = Path(scratch) / directory.name
        directory.rename(retired)
        sync_directory(directory.parent)
        for child in retired.iterdir():
            child.unlink()
        retired.rmdir()


def convert(root, action, *, from_factory=False):
    root = root.resolve(strict=True)
    if root == Path(root.anchor) or not root.is_dir():
        raise ValueError("Use a detached filesystem tree, not a system root")
    main, adapter, skill = (checked_path(root / relative) for relative in (MAIN, ADAPTER, SKILL))
    if action not in ("apply", "rollback") or (from_factory and action != "apply"):
        raise ValueError("Use --from-factory with apply")
    mode_path = checked_path(root / MODE)
    mode = read(mode_path)
    verify_baseline(read(root / CONFIG), CONFIG)
    live = read(main)
    if action == "apply":
        if from_factory:
            if hashlib.sha256(mode).hexdigest() != FACTORY_MODE_SHA256:
                raise ValueError("Unsupported factory OOBE mode")
            verify_baseline(CONVERSION_MODE, MODE)
        else:
            verify_baseline(mode, MODE)
        candidate = candidate_for(live)
        if adapter.exists() or skill.exists():
            raise ValueError("Conversion destinations must be absent")
        adapter_files, skill_files = payloads(live)
        metadata = {"original-main.js": main.stat()}
        if from_factory:
            adapter_files[SAVED_MODE] = mode
            metadata[SAVED_MODE] = mode_path.stat()
        # Publish the original first so an interruption can be rolled back.
        publish(adapter, adapter_files, 0o700, metadata)
        publish(skill, skill_files, 0o755)
        replace_file(main, candidate, metadata["original-main.js"])
        if from_factory:
            replace_file(mode_path, CONVERSION_MODE, metadata[SAVED_MODE])
        return "Welcome staged"

    if not adapter.exists():
        if hashlib.sha256(mode).hexdigest() != FACTORY_MODE_SHA256:
            verify_baseline(mode, MODE)
        verify_baseline(live, MAIN)
        if skill.exists():
            raise ValueError("Welcome directory has no matching rollback state")
        return "Stock baseline verified"
    original_file = adapter / "original-main.js"
    original = read(original_file)
    if live not in (original, candidate_for(original)):
        raise ValueError("SSM main process changed; preserve the conversion state")
    adapter_files, skill_files = payloads(original)
    saved_mode_path = adapter / SAVED_MODE
    saved_mode = None
    if saved_mode_path.exists():
        saved_mode = read(saved_mode_path)
        if hashlib.sha256(saved_mode).hexdigest() != FACTORY_MODE_SHA256:
            raise ValueError("Saved factory mode does not match the baseline")
        if mode not in (saved_mode, CONVERSION_MODE):
            raise ValueError("Study mode changed; preserve the conversion state")
        adapter_files[SAVED_MODE] = saved_mode
    else:
        verify_baseline(mode, MODE)
    verify_directory(adapter, adapter_files, state=True)
    if skill.exists():
        verify_directory(skill, skill_files)
    if saved_mode is not None and mode != saved_mode:
        replace_file(mode_path, saved_mode, saved_mode_path.stat())
    if live != original:
        replace_file(main, original, original_file.stat())
    if skill.exists():
        remove_directory(skill)
    remove_directory(adapter)
    return "Stock baseline restored"


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("apply", "rollback"))
    parser.add_argument("root", type=Path, help="detached filesystem tree")
    parser.add_argument("--from-factory", action="store_true", help="apply from the pinned factory OOBE mode")
    args = parser.parse_args()
    try:
        print(convert(args.root, args.action, from_factory=args.from_factory))
    except (OSError, ValueError) as error:
        parser.exit(1, f"{error}\n")


if __name__ == "__main__":
    main()
