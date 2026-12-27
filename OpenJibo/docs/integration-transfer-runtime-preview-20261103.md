# Explicit integration-transfer runtime preview

[`runtime-preview-41768412801`](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/tag/runtime-preview-41768412801)
implements private integration setup after a robot changes portal accounts.
The new owner configures calendar feeds and Home Assistant again. Pairing to the
same account preserves settings. A → B → A does not revive A's original proof,
feed or Home Assistant link.

Source: `cb33f0c46aacfa062e3fb351196f6e3be2641d8a`. Both images are Linux/amd64 with local
Whisper `base.en` and audio-focused FFmpeg. This is an opt-in prerelease; existing
image pins and default/recommended selectors are unchanged.

| Profile | Runtime image digest | Starter ZIP SHA-256 |
| --- | --- | --- |
| portable | `sha256:e624e4b665c671270ce9ce1f7368799c61c6111e2156fd9049fa9845c6a81d5a` | `376fc6636319a7819125edb44ba4e0bc3813d483ad127f2ae9e44743d0feb857` |
| avx2 | `sha256:0751de785ba77dd15725ba76ec5cee6c83624b1946c03eab6c212f64205abe92` | `6124c5876c6f3fb4230ddea4c7a3129c16ede5d63bfb8fb87d255959006f9e50` |

## Prepare and launch

Use the current trusted checkout, Python 3.9+ and a GitHub CLI supporting starter
attestation verification. From `OpenJibo`, prepare a fresh portable folder:

```text
python3 -I -B scripts/cloud/prepare-published-starter.py --channel preview --version runtime-preview-41768412801 --cpu-profile portable --destination /private/openjibo-transfer-preview
```

For Windows portable, use `py -3` with a local Docker Desktop Linux daemon; see
[Windows launch and acceptance](windows-portable-runtime-preview-20261103.md). Preparation
verifies the exact archive hash and source-bound signature before extraction;
it does not initialize private keys or start Docker. Keep the archive,
attestation and `SHA256SUMS` together when supplying local archive/attestation
files. Signature verification still requires its trusted CLI prerequisites.

Check the new installation before starting it:

```text
python3 -I -B scripts/cloud/launch-published-starter.py --directory /private/openjibo-transfer-preview --project jibo-transfer-preview --port 8099
```

Add `--start` to initialize its private environment and start that project after
the check passes. For AVX2, select `--cpu-profile avx2` during preparation and use
`--avx2-local-daemon` during launch on the same native Linux x86_64 daemon host.
CPU flags from a different client machine do not qualify the daemon host.

## Account transfer and recovery

Sign in again once after upgrade. Version 3 portal tokens bind the current
ownership generation. Keep the private signing key for subsequent restart and
restore continuity. Without a configured signing key or private status-password
fallback, each API process uses a random key and login is required after restart.

Integration snapshot schema 3 retains inactive encrypted records for recovery;
it does not erase shared household data. Older schema 1/2 files can be read
without rewriting them, and the next explicit mutation saves schema 3. An older
runtime supporting only schema 2 refuses the new file. Roll back with the complete
matching pre-upgrade backup and keys, with every API writer stopped. See
[integration ownership](integration-ownership.md) and the
[recovery guide](self-hosted-recovery.md), including the corrected legacy path
`/app/api/App_Data/user-integrations.json` for standard images.

Home Assistant needs its saved opaque link ID to reconnect automatically. An
instance name alone receives a fresh pairing code. Transfers revoke inactive
local connections; other instances recheck ownership on use. The encrypted file
store remains single-writer, and already dispatched external work is not cancelled.

## Source and inventory downloads

Use the [preview release files](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/tag/runtime-preview-41768412801)
and [SHA256SUMS](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41768412801/SHA256SUMS)
for this version. On December 2 the following assets were checked independently.

| Published files | Verified result |
| --- | --- |
| [FFmpeg 6.1.6 source](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41768412801/ffmpeg-6.1.6.tar.xz), [signature](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41768412801/ffmpeg-6.1.6.tar.xz.asc), and [release key](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41768412801/ffmpeg-devel.asc) | All three hashes matched the build pins and release checksums. GnuPG verified the archive against fingerprint `FCF986EA15E6E293A5644F10B4322F04D67658D8`. |
| [Whisper source](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41768412801/whisper-source.tar.gz) and [commit record](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41768412801/whisper-source-commit.txt) | The 1,881 archived files matched the paths, contents and executable bits in the upstream `371b5a7561823ab2bb32142d2751e35e7534727b` tree. The archive includes `LICENSE`. |
| [Portable SPDX](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41768412801/runtime-portable.spdx.json) and [AVX2 SPDX](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41768412801/runtime-avx2.spdx.json) | The two SPDX 2.3 files matched their release checksums and their copies in their respective runtime evidence ZIPs. Each listed 211 packages. |

A subsequent check used the two exact OCI digests listed above. In each
unstarted container, the FFmpeg source, signature, and key matched the
release downloads. All 12 files in the FFmpeg evidence directory, including
the build script, notices, and config header, matched the profile's evidence
ZIP. The Whisper source archive and commit record matched the release assets.

Both images shipped the same `libavutil.so.58.29.100` (SHA-256
`e3a5fba2f5398d16e8f2aca1649659dd3f27d5fb7397da80379e633ce558fd1a`).
Its embedded configuration matched the shipped header, including the
disabled GPL, version3, nonfree, and network options. The speech model in
both images was 147,964,211 bytes with the previously reviewed SHA-256
`a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002`.

Read-only ELF inspection of the same unstarted images compared six FFmpeg
files and 21 Whisper build files per profile. Their direct dependency names,
SONAMEs and library search paths matched across profiles. All six FFmpeg
files matched byte-for-byte. Of the Whisper files inspected, only
`libggml-cpu.so.0.20.2` differed between portable and AVX2.

Outside the bundled FFmpeg and Whisper libraries, the inspected files declared
five direct libraries. Both images contained matching copies of `libc.so.6`,
`libm.so.6`, `libgcc_s.so.1`, `libgomp.so.1` and `libstdc++.so.6`.
The package file lists and installed metadata associated those libraries with
`libc6`, `libgcc-s1`, `libgomp1` and `libstdc++6`. Each package's
copyright file was present and matched across profiles.

Several Whisper tools and libraries in the published preview have an empty
component at the end of their ELF search path. The source build now sets
the installed library directory explicitly and checks the CLI, server and
core shared libraries before packaging. The two published digests retain
their original bytes.

An independent conversion of the original OpenAI checkpoint reproduced
the full `base.en` file from both images. The pinned converter, historical
input assets and MIT notice evidence are in the
[model reproduction record](runtime-sbom-evidence.md#reproducing-the-shipped-ggml-model).
The native dependency review covers direct declarations for the inspected
media files. Transitive and runtime-loaded dependencies, complete notices
and stable release approval remain open.

The [native SQLite source review](runtime-sbom-evidence.md#native-sqlite-source-identity)
matched all 30 distinct native SQLite assets in these images to the exact vendor
package and checked their embedded SQLite source ID against the upstream release.

## Recorded acceptance

Source PR and merged-source CI each passed all five jobs and 2,780 backend tests
with zero skips. Independent verification checked both images, SBOMs and signed
starters; the ZIPs were reconstructed byte-for-byte from reviewed source.

Native Ubuntu acceptance passed 36 portable and 40 AVX2 parent checks. Each profile
also passed 20 actual HTTP/WebSocket ownership scenarios and six retained-state
checks after restart and after separate-volume restore. The audit compared
original device IDs, canonical robot IDs, creation times, loop associations,
primary selection, ownership/legacy generations and all stable encrypted fields
with the backup. Three private record generations remained encrypted while only
the current generation appeared through the API. Only expected Home Assistant
last-seen metadata advanced after restored reconnect.

Twenty recorded synthetic local-Whisper turns passed with Azure Speech disabled,
including restart/restore and overlapping AVX2 clients. Verification codes came
from synthetic typed hub turns. These are fixture observations, not a performance
SLA, physical microphone test or robot playback proof. Both actual signed
preparations passed on Windows. The [Windows portable runtime acceptance](windows-portable-runtime-preview-20261103.md) subsequently passed 38 parent checks and seven recorded-speech turns.
macOS/ARM/emulation and physical OOBE/repeat deployment acceptance remain separate gates.

The December 2 [portable rehearsal](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/46829019659)
repeated the owner-facing install on Ubuntu x86-64 with Docker Engine 28.0.4
and Compose 2.38.2. It verified the signed release ZIP, passed fresh loopback
health, and confirmed that synthetic data in both PostgreSQL databases and the
API volume survived API replacement. The backup passed checksum verification.
Both databases and the API volume were restored into a separate Compose project,
and the restored data survived another API replacement. Both projects were
stopped. The workflow publishes a redacted result and retains the backup only
inside the disposable runner.

An earlier run stopped at the backup step without enough information to
identify the cause. The successful run included the backup tool's redacted
diagnostics.

The initial AVX2 restore hit the host's exhausted Docker default address pools.
Its failure and logs were retained. The case resumed from the same verified
backup, environment and keys on a new restore-only subnet checked against host
routes and Docker networks. Two extra checks cover that range comparison and
backup re-verification. No older network was pruned or daemon configuration
changed. See [Docker network-pool recovery](self-hosted-docker-network-pools.md).
This was a successful resumed restore, not a first-attempt native run.

All new services are stopped with private keys, volumes and backups retained.
All 18 older running containers remained running without restart. No physical
Jibo or production cloud was changed. The release's
[acceptance summary](https://github.com/transcendentsoftware-jd/JiboExperiments/releases/download/runtime-preview-41768412801/acceptance-summary.json)
is a supplemental record, not an additional signed attestation subject. These
results do not certify all hosted tenant isolation, general version-pair upgrade
compatibility or stable/license readiness.
