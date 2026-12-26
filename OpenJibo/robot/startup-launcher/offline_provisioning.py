#!/usr/bin/env python3
"""Stage issued credentials, routes and boot mode in a detached Linux copy."""

import argparse
import base64
from contextlib import contextmanager
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import stat

JETSTREAM = "usr/local/etc/jibo-jetstream-service.json"
SERVER = "usr/local/etc/jibo-server-service.json"
CREDENTIALS = "var/jibo/credentials.json"
MODE = "var/jibo/mode.json"
FILES = (JETSTREAM, SERVER, CREDENTIALS, MODE)
BOOTS = ("normal", "oobe", "int-developer")
LIMIT = 1024 * 1024
MISSING_JETSTREAM = "allowMissingJetstreamForOfflineRehearsal"


class ForeignStagingError(ValueError):
    pass


def require(condition, message):
    if not condition:
        raise ValueError(message)


def unique_fields(pairs):
    fields = dict(pairs)
    require(len(fields) == len(pairs), "Duplicate JSON field")
    return fields


def parse(data):
    value = json.loads(data, object_pairs_hook=unique_fields)
    require(isinstance(value, dict), "Expected a JSON object")
    return value


def render(value):
    return (json.dumps(value, indent=2, allow_nan=False) + "\n").encode()


def absolute(path):
    path = Path(os.path.abspath(path))
    require(path.resolve() == path, "Symlinks are outside the offline trial")
    return path


def private(info):
    return info.st_uid == os.getuid() and info.st_mode & 0o077 == 0


def detached(root):
    require(root != Path("/") and private(root.stat()), "Use a private detached root")
    for line in Path("/proc/self/mountinfo").read_text().splitlines():
        mount = re.sub(r"\\([0-7]{3})", lambda m: chr(int(m[1], 8)), line.split()[4])
        point = Path(mount)
        require(point != root and root not in point.parents, "Use a copied tree without mount points")


@contextmanager
def locked_directory(directory):
    fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        require(private(os.fstat(fd)), "Use a private directory owned by the operator")
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield
    finally:
        os.close(fd)


def read_file(path, *, confidential=False, limit=LIMIT):
    absolute(path)
    try:
        fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
    except FileNotFoundError:
        return None
    with os.fdopen(fd, "rb") as stream:
        info = os.fstat(stream.fileno())
        require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1 and not os.listxattr(fd),
                "Expected a regular unlinked-copy file without extended attributes")
        require(not confidential or private(info), "Provisioning inputs and journal must be private")
        data = stream.read(limit + 1)
        require(len(data) == info.st_size and len(data) <= limit, "Invalid or changing file size")
    return {"bytes": base64.b64encode(data).decode("ascii"),
            "mode": stat.S_IMODE(info.st_mode), "uid": info.st_uid, "gid": info.st_gid}


def content(record):
    return base64.b64decode(record["bytes"], validate=True)


def sync(directory):
    fd = os.open(directory, os.O_RDONLY | os.O_DIRECTORY)
    try:
        os.fsync(fd)
    finally:
        os.close(fd)


def staging_path(path, trial_id):
    return path.with_name(f".{path.name}.openjibo-{trial_id}.tmp")


def has_staging(stage):
    try:
        info = stage.lstat()
    except FileNotFoundError:
        return False
    require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1, "Unexpected trial staging entry")
    return True


def count_foreign_staging(staged):
    count = 0
    for name, owned in staged.items():
        prefix = f".{Path(name).name}.openjibo-"
        for path in owned.parent.glob(f"{prefix}*.tmp"):
            if path != owned and re.fullmatch(r"[0-9a-f]{24}\.tmp", path.name[len(prefix):]):
                count += 1
    return count


def discard_staging(stage):
    if has_staging(stage):
        stage.unlink()
        sync(stage.parent)


def replace(path, record, stage):
    discard_staging(stage)
    if record is None:
        path.unlink()
    else:
        fd = os.open(stage, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW, 0o600)
        try:
            with os.fdopen(fd, "wb") as stream:
                info = os.fstat(stream.fileno())
                if (info.st_uid, info.st_gid) != (record["uid"], record["gid"]):
                    os.fchown(stream.fileno(), record["uid"], record["gid"])
                os.fchmod(stream.fileno(), record["mode"])
                stream.write(content(record))
                stream.flush()
                os.fsync(stream.fileno())
            os.replace(stage, path)
        finally:
            stage.unlink(missing_ok=True)
    sync(path.parent)


def record(data, original=None, mode=None):
    original = original or {"uid": os.getuid(), "gid": os.getgid(), "mode": 0o600}
    result = {**original, "bytes": base64.b64encode(data).decode("ascii")}
    if mode is not None:
        result["mode"] = mode
    return result


def hostname(value):
    return isinstance(value, str) and len(value) <= 253 and all(
        re.fullmatch(r"[a-zA-Z0-9](?:[a-zA-Z0-9-]{0,61}[a-zA-Z0-9])?", label)
        for label in value.split("."))


def prepare(plan, before):
    fields = {"credentials", "apiHost", "apiPort", "hubHost", "hubPort", "socketSuffix", "mode"}
    require(set(plan) - {MISSING_JETSTREAM} == fields,
            "Unexpected provisioning input fields")
    if before[JETSTREAM] is None:
        require(plan.get(MISSING_JETSTREAM) is True, "Missing Jetstream baseline requires offline rehearsal opt-in")
        jetstream = {"HubClient": {"region-settings": {}}}
    else:
        require(MISSING_JETSTREAM not in plan, "Jetstream is already present in the baseline")
        jetstream = parse(content(before[JETSTREAM]))
    credentials = plan["credentials"]
    require(isinstance(credentials, dict) and set(credentials) == {"accessKeyId", "secretAccessKey", "region"},
            "Expected issued device credential fields")
    for key, pattern in (("accessKeyId", r"[!-~]{1,128}"), ("secretAccessKey", r"[!-~]{16,256}"),
                         ("region", r"[a-z0-9][a-z0-9-]{0,62}")):
        require(isinstance(credentials[key], str) and re.fullmatch(pattern, credentials[key]),
                "Invalid issued credential field")
    require(not any(char in credentials["accessKeyId"] for char in "/,"), "Invalid issued credential field")
    require(plan["mode"] in BOOTS, "Unsupported stock boot mode")
    for key in ("apiHost", "hubHost"):
        require(hostname(plan[key]), "Invalid route hostname")
    for key in ("apiPort", "hubPort"):
        require(type(plan[key]) is int and 1 <= plan[key] <= 65535, "Invalid route port")
    suffix = plan["socketSuffix"]
    require(isinstance(suffix, str) and suffix[:1] in ("-", ".") and hostname(suffix[1:]),
            "Invalid notification socket suffix")

    server, mode = (parse(content(before[path])) for path in (SERVER, MODE))
    hub = jetstream["HubClient"]
    regions = hub["region-settings"]
    notifications = server["NotificationSubsystem"]
    require(isinstance(regions, dict) and isinstance(notifications, dict) and mode["mode"] in BOOTS,
            "Unsupported baseline config")
    region = credentials["region"]
    routes = {"entrypoint_hostname": plan["apiHost"], "entrypoint_port": plan["apiPort"],
              "hub_hostname": plan["hubHost"], "hub_port": plan["hubPort"], "hub_secure": True}
    regions[region] = {**regions.get(region, regions.get("api", {})), **routes}
    hub["override"] = {**hub.get("override", {}), **routes}
    notifications["serverURLSuffix"] = suffix
    mode["mode"] = plan["mode"]
    candidate = {}
    for path, value in zip(FILES, (jetstream, server, credentials, mode)):
        data = render(value)
        require(len(data) <= LIMIT, "Candidate exceeds the offline file limit")
        candidate[path] = record(data, before[path], 0o600 if path == CREDENTIALS else None)
    return candidate


def observe(root):
    return {name: read_file(root / name) for name in FILES}


def save(journal, trial, stage):
    data = render(trial)
    wrapper = {"sha256": hashlib.sha256(data).hexdigest(), "payload": base64.b64encode(data).decode("ascii")}
    replace(journal, record(render(wrapper)), stage)


def transact(action, root, state, plan=None):
    root, state = absolute(root), absolute(state)
    require(not root.is_relative_to(state) and not state.is_relative_to(root),
            "Journal and copied root must be separate")
    detached(root)
    journal = state / "journal.json"
    with locked_directory(root), locked_directory(state):
        info = root.stat()
        identity = [str(root), info.st_dev, info.st_ino]
        state_info = state.stat()
        trial_id = hashlib.sha256(render([str(state), state_info.st_dev, state_info.st_ino])).hexdigest()[:24]
        staged = {name: staging_path(root / name, trial_id) for name in FILES}
        journal_stage = staging_path(journal, trial_id)
        pending_files = sum(has_staging(path) for path in staged.values())
        pending_journal = has_staging(journal_stage)
        current = observe(root)
        foreign_staging = count_foreign_staging(staged)
        if action != "status" and foreign_staging:
            raise ForeignStagingError("Staged files belong to a different journal")
        saved = read_file(journal, confidential=True, limit=16 * LIMIT)
        if action == "prepare":
            require(saved is None, "Use a fresh journal directory")
            require(pending_files == 0, "Staged files exist without a prepared journal")
            require(all(current[path] is not None for path in (SERVER, MODE)),
                    "Baseline server-service and mode files are required")
            payload = read_file(plan, confidential=True)
            require(payload is not None, "Provisioning input is missing")
            candidate = prepare(parse(content(payload)), current)
            save(journal, {"root": identity, "before": current, "after": candidate, "rollbackStarted": False},
                 journal_stage)
            require(observe(root) == current, "Baseline changed during preparation")
            return {"prepared": True, "syntheticJetstream": True} if current[JETSTREAM] is None else {"prepared": True}

        require(saved is not None, "Prepare a journal first")
        wrapper = parse(content(saved))
        data = base64.b64decode(wrapper["payload"], validate=True)
        require(hashlib.sha256(data).hexdigest() == wrapper["sha256"], "Journal digest mismatch")
        trial = parse(data)
        require(trial["root"] == identity, "Journal belongs to a different copied tree")
        before, after = trial["before"], trial["after"]
        require(set(before) == set(after) == set(FILES), "Unexpected journal write set")
        clean = all(current[name] in (before[name], after[name]) for name in FILES)
        if action == "status":
            pending = pending_files + pending_journal
            settled = pending == 0 and foreign_staging == 0
            return {"baselineRestored": current == before and settled,
                    "candidateInstalled": current == after and settled,
                    "pendingStagedFiles": pending, "foreignStagedFiles": foreign_staging,
                    "rollbackStarted": trial["rollbackStarted"], "unexpectedChanges": not clean or foreign_staging > 0}
        require(clean, "Unexpected change in write set; no changes made")
        if action == "rollback":
            if not trial["rollbackStarted"]:
                trial["rollbackStarted"] = True
                save(journal, trial, journal_stage)
            desired, ordered = before, reversed(FILES)
        else:
            require(not trial["rollbackStarted"], "Rollback began; use a fresh journal to apply again")
            desired, ordered = after, FILES
        for name in ordered:
            path = root / name
            require(read_file(path) == current[name], "File changed during transaction")
            if current[name] != desired[name]:
                replace(path, desired[name], staged[name])
            else:
                discard_staging(staged[name])
        discard_staging(journal_stage)
        require(observe(root) == desired and not any(has_staging(path) for path in staged.values())
                and not has_staging(journal_stage), "Transaction readback failed")
        return {"baselineRestored": True} if action == "rollback" else {"candidateInstalled": True}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("prepare", "apply", "status", "rollback"))
    parser.add_argument("--root", required=True, type=Path)
    parser.add_argument("--state", required=True, type=Path)
    parser.add_argument("--input", type=Path)
    args = parser.parse_args()
    if (args.action == "prepare") != (args.input is not None):
        parser.error("--input is required for prepare only")
    try:
        print(json.dumps(transact(args.action, args.root, args.state, args.input), sort_keys=True))
    except ForeignStagingError:
        parser.exit(1, "Offline transaction stopped. Resume recovery with the journal that owns the staged files.\n")
    except (OSError, ValueError, KeyError, TypeError, AttributeError):
        parser.exit(1, "Offline transaction stopped. Preserve the journal and inspect the copied tree.\n")


if __name__ == "__main__":
    main()
