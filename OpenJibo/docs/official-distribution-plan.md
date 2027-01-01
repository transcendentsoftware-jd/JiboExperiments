# Official site, builds and hosting starters

For the current owner-facing entry points and Windows/macOS/Linux delivery
matrix, see the [platform setup guide](platform-setup-guide.md). Host prerequisite
checks now have a bounded, read-only checker; they do not certify installation,
image compatibility or conversion. Historical release evidence below retains
its original scope.

## Current preview qualification

The [signed integration-transfer preview](integration-transfer-runtime-preview-20261103.md)
is published with pinned images and versioned starter ZIPs. Follow the
[platform setup guide](platform-setup-guide.md) for prerequisites, the current
downloads and the supported preview paths.

| Host path | Verified preview scope | Remaining acceptance |
| --- | --- | --- |
| Native Ubuntu x86-64 | Portable and AVX2 fresh installs, synthetic robot sockets and recorded speech. The [signed portable restore](self-hosted-recovery.md#rehearse-recovery-into-a-separate-installation) verified separate volumes, retained writes across restart, and unchanged source data. | Physical robot behavior and supported version-pair updates and rollback. |
| Windows x86-64 with Docker Desktop Linux | [Signed portable installation and recovery](windows-portable-runtime-preview-20261103.md#recorded-windows-acceptance), [one portable upgrade pair](preview-upgrade-recovery-20261103.md#windows-portable-signed-upgrade-and-recovery), and [opt-in AVX2 fresh install and same-release recovery](windows-portable-runtime-preview-20261103.md#avx2-launch-and-recovery-rehearsal). | Physical robot behavior, additional portable version pairs, and AVX2 cross-version recovery. |
| Ubuntu ARM64 | [Native source install, restore and synthetic speech](platform-setup-guide.md#linux-arm64-setup). | Signed ARM64 downloads and physical ARM64 host qualification. |
| macOS | The [published offline conversion demo](offline-conversion-review-preview-20261104.md#macos-rehearsal) ran on native Intel and Apple Silicon GitHub runners with synthetic inputs. | Self-hosted server acceptance and physical conversion on each supported Mac path. |

These are experimental previews. Stable-channel metadata, redistribution
approval, and native robot conversion and OTA acceptance remain open. This
plan does not authorize artifact publication, DNS changes, new hosting costs,
server enrollment or robot changes.

The opt-in `-Image` / `--image` source starter uses one digest-pinned image for
the API and migrations without rebuilding. The offline, allowlisted
[standalone ZIP builder](standalone-starter-packaging.md) remains the
packaging foundation.

The launcher foundation also validates resolved Compose configuration quietly
after `.env` initialization and before startup. Configuration failure blocks
that startup attempt; it does not certify an image, database or upgrade.

Fresh-environment initialization generates per-install encryption values instead
of copying shared sample values. Existing keys are preserved, not rotated. This
is a packaging prerequisite. The local bundle builder removes source-build
dependencies and host PostgreSQL exposure from its generated Compose file;
native source-built install and restore evidence is recorded below. Signed
preview bundles have separate platform-specific acceptance. Stable release
certification remains pending.

An offline pre-extraction verifier checks the whole ZIP against an independently
trusted SHA-256 and validates the bounded archive/manifest contract. It does not
replace signed release metadata or establish trust in an arbitrary supplied
checksum. The [candidate inspection](starter-image-candidate-20260927.md) records
an existing private image and the remaining local install-test prerequisites.

Robot OS and on-device software have a separate
[build and OTA delivery lane](robot-build-and-ota-plan.md), integrating with
the stock update process. Server container updates do not replace this work.

## Product and ownership boundaries

`openjibo.com` is the neutral revival-group entry point. It should promote the
community reviving Jibo and help owners choose a supported path, not funnel
every owner into a paid provider. `cloud.openjibo.com` is the separately operated
managed membership service. JiboExperiments owns the shared robot runtime and
its release tooling; JiboAutoMod owns conversion/onboarding orchestration.
Provider starters configure that runtime rather than fork it or reproduce the
commercial control plane. Do not redistribute proprietary robot images as part
of a runtime release; document supported owner-supplied recovery inputs.

The immediate delivery priority remains the closed production cloud preview.
Site content and offline packaging work can progress alongside it; public
downloads and network admission each require their own acceptance evidence.

## Neutral site delivery

Deliver an accessible, mobile-friendly site with:

- Revival-group mission, contributors, community/help and source links; use
  approved branding and clearly distinguish the revival project from Jibo, Inc.
- A "bring my Jibo back" journey for OOBE, v1/Pegasus and v2 robots, linked to
  the supported conversion matrix, prerequisites, recovery and AutoMod.
- A hosting comparison covering local requirements, offline behavior, security,
  ownership, network features and operational responsibility—not only price.
- Downloads and versioned documentation with stable/preview status, supported
  CPU/OS/host matrix, release notes, limitations and verified artifact identity.
- Provider selection that distinguishes official-runtime compatibility from
  endorsement, uptime guarantees or a provider's billing/account system.
- Upgrade, recovery, diagnostics, known issues and security-reporting paths.

Acceptance: all primary journeys work without a managed-service login; keyboard
navigation and small-screen layouts pass; download links correspond to tested
releases; unimplemented options are labeled planned rather than offered as live.
Select the public source repository/hosting and confirm domain/branding authority
before deployment. Do not move the neutral site into the private membership app.

## One runtime, three distribution profiles

| Profile | Package and operator path | Admission and network boundary |
| --- | --- | --- |
| Self-hosted isolated | Pinned source checkout or a signed prebuilt preview ZIP for a verified host path | Owner-operated; independent of the managed control plane. HTTP or HTTPS is a deployment choice, not proof of robot count or permission to bypass authentication. |
| Self-hosted hybrid | Official runtime image and owner-fleet configuration/container starter | HTTPS, trusted-server enrollment and lifecycle/credential management; accepts only its owner's fleet. Network features must report degraded/offline states explicitly. |
| Managed provider | Same official runtime with provider deployment bundles and host adapters | HTTPS, approved network registration, controlled multi-owner admission, provider-neutral identity integration. Never bundle OpenJibo Cloud's private membership/billing code or operator secrets. |

Tokenless single-robot compatibility remains a separate explicit restricted
option, not the definition of self-hosting. A public self-hosted server is not
automatically a trusted ecosystem provider. A trusted build alone does not
authorize a server or prove customer ownership.

## Existing foundations to reuse

- `docker-compose.yml`, `Dockerfile` and `.env.example` define the source-built
  isolated stack and persistent database/media paths.
- `scripts/cloud/Invoke-OpenJiboSelfHostedStack.ps1` and
  `scripts/cloud/invoke-openjibo-self-hosted-stack.sh` initialize/run that stack.
- `.github/workflows/openjibo-cloud-ci.yml` (repository root) exercises runtime
  tests, Compose and fake-robot connectivity.
- `.github/workflows/openjibo-cloud-managed-deploy.yml` and `infra/azure/`
  provide the current Azure deployment foundation, not general multi-cloud
  provider installation or a public mirror service.
- The [platform setup guide](platform-setup-guide.md) routes signed preview
  installs. Use the [self-hosted runbook](self-hosted-runbook.md) for source
  builds and operator configuration.

## Release and package contract

Build once from a reviewed source commit. Promote the same tested artifacts;
do not rebuild different binaries under an existing version. A release should
include an immutable image digest, source commit/build provenance, signature,
checksums, dependency/license notices and SBOM, plus versioned starter bundles.
Publish only CPU architectures exercised by CI and a supported-host test. Local
speech/model variants must be explicit; do not promise ARM64 or every model
because the source can theoretically compile there.

Ubuntu ARM64 source qualification is recorded for `619ccdcbe33c728ec22f14178edeff4c0dd22b0e`.
The [native starter rehearsal](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/46857104407)
passed first start, repeat start, and separate-volume restore with both database
ledgers intact. The [portable audio rehearsal](https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/46857100811)
passed three recorded test turns at the same source revision. These results cover
hosted Ubuntu 24.04 ARM64 source builds. For a downloadable ARM64 preview, run
both ARM64 rehearsals and runtime CI on the exact publication revision, then
independently verify the resulting registry digest and starter archive. Keep
physical Raspberry Pi and macOS host acceptance separate.

A starter bundle contains versioned Compose/configuration templates, image
locks, platform and runtime compatibility metadata, migration requirements,
health/smoke checks and upgrade/recovery instructions. It contains no passwords,
private keys, user data or already-enrolled server identity. Generate credentials
per installation and persist them across upgrades; never silently regenerate
data-encryption keys. Isolated installation must not require a Cloud account.

The [digest-scoped SBOM evidence lane](runtime-sbom-evidence.md) scans the existing
signed portable/AVX2 preview without rebuilding or deploying it. It retains
native/SPDX inventories and a gap report. SPDX signing and independent positive/
negative signature verification passed for both exact preview images. Supplemental
native/model notices and owner license review remain stable-release gates; neither
the scanner nor the signature approves redistribution terms.

Host adapters supply infrastructure/networking, HTTPS, secret injection,
storage, backup and process lifecycle—not host-specific forks of robot logic.
Start with generic Docker Compose/Linux and the existing Azure path. Track
AWS and Google Cloud adapters as separate future deliverables, not supported
targets until fresh install, persistence, update and recovery tests pass.
Additional hosts can implement the same documented adapter contract.

## Updates, mirrors and recovery

### Agreed installer and site sequence, 2026-10-01

The [published acceptance record](published-starter-acceptance-20261006.md)
now covers portable Linux install, restart persistence, separate backup/restore
and acoustic checks, plus the actual published AVX2 image on the restored stack.
The targeted portable preview preparer is implemented with explicit version,
checksum and new-directory enforcement. It does not start Docker or constitute
the full installer. Native-Linux runtime-host checks and an explicit fresh-only
launch command are implemented with regression coverage; user-reported native
portable launcher health, two-robot sockets and three acoustic turns passed.
The next release-trust foundation is [signed starter ZIP provenance](starter-provenance.md)
and its [first verified publication](published-starter-provenance-20261006.md).
Reviewed two-version preparer/launcher pin integration is in place; the signed
candidate's actual preparation and payload checks passed without Docker startup.
User-reported fresh signed-candidate Linux launch, two socket batches and six
acoustic turns passed on 2026-10-09. Exact-candidate API/database restart
persistence and isolated restore with successful socket/audio probes are now
recorded too. These October results applied to the exact releases then tested.
The current matrix above records the later signed Windows and Ubuntu previews.
Stable channel selection and signed channel metadata remain separate
deliverables.

Publish a neutral site preview with hosting choices, exact preview downloads,
limitations and isolated fresh-install instructions. A site is a useful test
entry point, not a technical prerequisite for testing a bundle. Keep
`openjibo.com` DNS unchanged until the public-host/domain cutover is reviewed.

Start with a targeted preview installer, tied to an exact bundle checksum and
image digest. Download, inspect, then run; do not recommend piping a remote script
into a shell. Once stable acceptance exists, the default channel selects the
latest approved stable release; `--version` selects a reproducible release and
`--channel preview` explicitly opts into experimental builds. No stable selector
is available before a stable release exists. Portable is the default; AVX2
requires explicit validation of the actual Docker runtime host.

The installer validates prerequisites and verified release metadata, initializes
fresh-install secrets, and starts pinned images in an unused project/directory.
It must not silently upgrade an existing stack, rotate keys or reuse live data.
Upgrades are a separate operator-reviewed command with backup, compatibility,
migration and recovery checks. Signed metadata/trust-root work remains a gate
before claiming a stable or mirror-safe installer.

Channels such as stable/preview resolve through authenticated release metadata
to immutable artifacts. A mutable `latest` tag is not an installation identity.
Use a reviewed signing/trust-root design with key rotation/revocation and
metadata expiry/version checks; checksum files on the same untrusted mirror
do not establish authenticity or prevent downgrade/replay attacks.

Mirrors replicate approved bytes and signed metadata. They are download
locations, not signing authorities: verify identity, signature and digest before
use and retain those checks after mirror fallback. Reject arbitrary redirect
hosts or insecure transport; stale metadata must not silently select an older
release. Test primary unavailable, corrupt mirror, stale/replayed metadata,
revoked signer and partially downloaded artifacts. Offline users need an
explicit verified import route with the last trusted metadata and a documented
freshness limitation—not an authentication bypass.

Default updates are operator-reviewed, not unattended migration. The updater
must inventory current version/config/data compatibility, preview the change,
check disk/resources, require verified backups, lock out concurrent updates,
verify/download artifacts, apply compatible migrations, start the candidate,
and run health plus robot protocol smoke before declaring success. Preserve
configuration, keys, identity and volumes. An old image is not a safe database
rollback after an incompatible migration: require a tested restore or forward
repair plan. Never run `docker compose down -v` as an upgrade/recovery shortcut.

## Issue-sized delivery queue

| Order | Deliverable | Exit evidence |
| --- | --- | --- |
| D1 | Source-to-prebuilt starter packaging foundation | Local/offline preparation and explicit digest launcher mode; rejects tags and keeps API/migrator images identical. No official image or downloadable bundle is implied, and no automatic publish/install occurs. |
| D2 | Official build/publish pipeline and trust metadata | Protected release approval, pinned source/digests, provenance/signatures/SBOM and tested architectures; tamper/replay checks pass. Registry and signing ownership approved. |
| D3 | Isolated download bundle and install smoke | Fresh Windows/Docker Desktop and Linux installs; authenticated robot protocol test; persistence/restart and backup/restore evidence; offline control-plane independence. |
| D4 | Neutral site and download catalog | Approved copy/branding, hosting/DNS, accessible journeys and only verified release links; provider choices remain neutral. |
| D5 | Hybrid starter and network lifecycle | Trusted registration/renewal/revocation, HTTPS, owner-fleet-only admission and outage behavior proven. |
| D6 | Managed-provider starter and host adapters | Multi-owner isolation, provider-neutral auth integration, generic/each cloud-host install and recovery matrix. |
| D7 | Update client, mirrors and support lifecycle | Signed/fresh metadata checks, mirror failover, locking/interruption recovery, migrations and restore rehearsal; supported-version/deprecation policy. |

Packaging does not remove the separate runtime reliability, ownership,
entitlement or provider admission gates. Mark each profile experimental until
its own exit evidence is retained; do not advertise all three as production-ready
because one image has been published.
For D3, D5 and D6, record the exact starter version, image digest, supported
host/platform and OOBE/v1/v2 device test matrix in each release's acceptance
record; success for one profile/device does not certify the others.

### Current local acceptance evidence

The [starter acceptance record](starter-acceptance-20260927.md) covers the local
Docker Desktop install, authenticated socket checks, persistence and separate
backup/restore rehearsal. The [speech acceptance record](speech-build-preflight-20260928.md)
adds an explicitly built local Whisper image, offline acoustic transcription,
same-socket repeated turns and cloud-response speech instructions. Neither is
an official published release. Independent native-Linux installation has since
passed the checks recorded below; actual robot speech playback remains a D3 gap.
Stable release trust remains D2 work. Do not infer hybrid or managed-provider certification from these isolated
tests.

### Linux x64 application payload candidate

The Docker build accepts `OPENJIBO_APP_RUNTIME=linux-x64` for
`--platform linux/amd64`. This selects the Linux x64 native application
assets for both the API and the migration runner while keeping their .NET
publishes framework-dependent. An omitted argument uses the existing
portable publish. ARM64 and other targets continue to use that path.

For a local candidate, run from `OpenJibo`.

```bash
docker build --platform linux/amd64 \
  --build-arg OPENJIBO_APP_RUNTIME=linux-x64 \
  --build-arg USE_UBUNTU_HTTPS=true \
  --tag openjibo-runtime:linux-x64-candidate .
```

For a signed preview, select `application_publish=linux-x64` with
`architecture=amd64` in the protected publication workflow. The default is
`portable`. The publisher records the selected mode and checks both
application dependency targets before pushing either candidate. The
independent verifier can use the same mode to check the pulled digests and
compare the receipt with the publisher's artifact. Its default `legacy`
mode allows reviewing existing previews from before this label was added.

The unpublished speech rehearsal also accepts `application_publish=linux-x64`.
With `architecture=amd64` and `ffmpeg_profile=audio`, it exercises the
portable and AVX2 images with synthetic robot audio over the protocol
sockets and records the verified publish mode alongside the run evidence.

The detached publish rehearsal removed 34 foreign-platform files per app.
It verified SQLite and SQL Server through both application dependency trees,
and checked PostgreSQL migrations, API startup, and persisted account login
on the portable and AVX2 runtime bases. The candidate must pass the image
smoke before it is considered for the public preview.

### Native Linux progress, 2026-09-30

The [native Ubuntu record](native-linux-acceptance-20260928.md) now covers fresh
build/startup, authenticated sockets, restart persistence, separate database and
volume restore, and acoustic turns. The [AVX2 experiment](whisper-avx2-experiment.md)
records successful portable/AVX2 comparisons and a second synthetic phrase.
Actual robot microphone input and playback remain pending; development proceeds
with that gate visible. Broader speaker/noise coverage and encrypted user-data
restore fixtures also remain outstanding.

`openjibo-speech-build-preview.yml` adds manual build validation for Linux/amd64
portable and AVX2 candidates. It retains source commit, image ID, model checksum,
CMake flags and server executable smoke evidence. It does not push images,
publish downloads, sign artifacts, or deploy. CI evidence artifacts contain
metadata only; they are not installable packages. The first run passed both
profiles: https://github.com/transcendentsoftware-jd/JiboExperiments/actions/runs/36769399458.
These checks cover compilation/executable startup, not acoustic behavior on CI.
Signing policy, SBOM/license review and stable release metadata remain D2
deliverables. Registry ownership and preview starter linkage are now in place.

Registry ownership is now settled: Transcendent-Software-LLC owns
`ghcr.io/transcendent-software-llc/openjibo-runtime`. The
[publication record](runtime-registry-publication.md) records successful portable
and AVX2 publication, digest-pinned starter ZIP verification, and independent
registry-pull/provenance verification. Package visibility was made public by the
owner, and anonymous manifest reads for both exact digests returned 200 with
matching identities. Signed SBOM inventory and independent signature checks are
now recorded in the [runtime evidence record](runtime-sbom-evidence.md); complete
license/notice review and stable release trust remain pending. No stable/latest
tag, production deployment or robot change was made.

### Release-review progress, 2026-10-11

Both pinned profiles now have offline dependency checklists, shipped notice
collections and exact-version NuGet manifest evidence. Linux jobs additionally
verified 51 scanner-supplied NuGet content hashes and retained 27 selected notice
files; two framework package hashes and notice completeness remain open. Exact
Ubuntu FFmpeg source candidates have passed local descriptor-listed checksum
checks. Nonexecuting reads of both shipped FFmpeg libraries now confirm the
same embedded configuration, including `--enable-gpl` and `--enable-shared`;
do not treat this Ubuntu build as LGPL-only. Both shipped speech models match
the reviewed publisher LFS size/SHA-256. Source signatures, complete native
build/source matching, model conversion/terms review and notice coverage remain
open; these narrow checks do not clear redistribution or stable promotion.

The owner selected a smaller audio-focused FFmpeg candidate on 2026-10-11.
Its [opt-in experiment](ffmpeg-audio-candidate.md) preserves the distro default
and existing published images while validating a restricted, source-pinned build.
This selection is not stable approval or a waiver of redistribution obligations.
The isolated converter and both full portable/AVX2 acoustic/socket candidates
have since passed, with retained evidence in that experiment record. A new
preview publication and independent digest/provenance/signed-inventory checks
have now passed. Both portable and explicitly selected AVX2 published starters
passed native Ubuntu acceptance over SSH, including recorded audio, restart
persistence and sockets. AVX2 additionally passed two-client overlap and a
second phrase. The [new candidate record](audio-preview-publication-20261011.md)
preserves the exact identities, observations and candidate-specific owner-review
bundles. Publication/build defaults and existing deployments are unchanged;
this remains experimental, not stable or the site's recommended default.

The future Whisper build now guards its release tag with the exact upstream
commit and retains a checksummed pre-compilation source archive. Both guarded
CPU-profile builds and acoustic/socket checks passed without publication. The
new candidate record also retains independent file-level comparisons of both
framework packages: 332 selected NuGet payload files matched per image,
including an explicitly mapped relocated host library. These checks add source
identity and file-linkage evidence; they do not clear signature trust, complete
corresponding source, notices or model terms.

This advances D2 evidence, not stable approval. Next technical work is completing
notice coverage, source/build and model linkage, and preparing the exact-image
owner-review packet. Physical-robot acceptance remains deferred at the user's
request. D4 public-site/domain rollout, D5 hybrid admission, D6 managed-provider
starters, D7 updates/mirrors, AutoMod conversion/onboarding and the separate
robot-build/OTA lane remain distinct deliverables; none is certified by these
isolated-runtime package checks.

The [guarded-source preview](guarded-source-preview-publication-20261011.md)
has now been published under a fresh identity and passed independent image,
SPDX and starter provenance verification. Both exact digests passed native
Ubuntu preparation, fresh startup, sockets, recorded local speech and restart
persistence; AVX2 also passed overlap and a second phrase. Preparation/launch
requires explicit version/profile selection, with unchanged recommendations
and no deployments. Both exact profiles subsequently passed fresh synthetic
backup/restore and post-restore socket/local-speech checks. A new image-bound
review packet verifies the downloaded signed SPDX bytes and retains fresh notice
copies and exact NuGet manifests without treating declarations as clearance.
Owner-review/licensing, physical-robot and upgrade/rollback gates remain open;
no previous-image findings are silently transferred to this one. A change to the
recommended experimental download was subsequently approved by the owner on
2026-10-11; site instructions now select the new exact version. Stable/latest,
runtime deployment, custom domains and existing-installation updates remain
separate gates.
