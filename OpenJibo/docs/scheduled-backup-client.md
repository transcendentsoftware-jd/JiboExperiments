# Detached scheduled backup runner

The Node runner processes one authenticated scheduled backup poll. A null poll
means no work is due. A command supplies an upload ID. The runner accepts a
binary capture stream, writes it to a size-bounded private spool, and sends the
archive path, byte count, SHA-256 and upload ID to an injected upload adapter.
A successful adapter receipt must match the upload ID, byte count and digest.

The caller supplies an existing POSIX state directory owned by the process
user, a maximum byte count, and poll, capture and upload adapters. The poll
adapter owns authentication for the signed `OpenJiboBackup_1.Poll` operation.
The capture adapter owns the archive export. The upload adapter owns server
authentication and receipt validation. The runner supports the stock Node
6.9.2 runtime and current Node in the detached fixture.

The runner records the upload ID before capture. A second poll for the same
ID skips capture and upload, including after a lost or mismatched receipt.
A replacement lease can supply a different upload ID. The runner removes the
spool when the attempt returns. An abrupt process exit can leave an incomplete
spool in the private attempt directory. Recovery can inspect that directory
while the marker continues to suppress blind replay.

On Linux, callers can set `anonymousSpool: true`. The runner unlinks the file
before capture and passes an in-process procfs path to the upload adapter. The
adapter must finish reading before its upload promise settles. The kernel
releases the file after process exit. The empty attempt directory survives
and prevents replay. The loopback HTTPS transport supports this path. The
forced-exit fixture kills the runner after reading the archive and verifies
that the same ID is skipped and a fresh ID can complete.

A local producer can pass a completed detached archive to
openDetachedBackupCapture with the upload ID, byte count and SHA-256 it
recorded. The archive must be a private regular file in an owned private
directory. The adapter opens the file once, refuses links, and the runner
checks the receipt against the staged bytes before invoking the upload adapter.
The caller retains the producer's original file.

Where the local producer has exclusive knowledge that the writer has
finished, it can use publishDetachedBackupArchive to copy a private source
into a private ready directory. The helper bounds the copy, checks for
source changes, syncs the bytes, and publishes an upload-ID filename without
overwriting a previous archive. It returns the pathname and receipt after
syncing the ready directory. The helper depends on the producer's completion
signal and does not invoke the stock backup operation or its uploader.

The signed HTTPS fixture exercises this receipt-bound handoff with synthetic
archive bytes. A stock archive producer, its data scope, and physical restore
still need qualification before the runner can be installed.

The signed HTTPS protocol is covered by a separate loopback fixture.
[Signed scheduled backup transport](scheduled-backup-transport.md)
