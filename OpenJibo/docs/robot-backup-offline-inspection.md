# Offline robot backup archive inspection

Use a detached private copy and a separately retained receipt with its byte
count and SHA-256. Run this from the repository root with Python 3.

```bash
python3 -B OpenJibo/scripts/bootstrap/inspect-robot-ota-package.py "$archive" \
  --inspect-backup --expected-bytes "$receipt_bytes" --expected-sha256 "$receipt_sha256"
```

The check streams a bzip2 USTAR archive with compressed and expanded size
limits of 512 MiB and 4 GiB. It accepts regular files and directories, checks path boundaries,
and rejects links, special entries, duplicates, truncated content, and
trailing compressed data. Its summary contains counts and byte totals.
It leaves the archive intact and performs no extraction.

Test this against synthetic files before using a stock copy. An unsupported
format or member type requires a separate review. Archive scope, legacy
encryption, restore compatibility, and a healthy reconnect still require
study-unit evidence before offering this procedure as a customer restore.
