# Startup 0.3.0 late launcher

The launcher runs after the local Skill Service Manager (SSM) has completed
startup. It polls for one loopback `skills-service` record and one registration
for `/opt/jibo/Skills/openjibo-startup`. It verifies the pinned 0.3.0 payload
before sending one `POST /launch-dev`. This legacy SSM route reads raw JSON text,
so the request uses `text/plain`.

The caller supplies exactly one of `isSsmReady()` or the asynchronous
`observeSsmReady(callback)`, plus `verifyPackage()` to `launchWhenReady()`.
The readiness check confirms startup independently of HTTP availability, which
can precede the waiting screen. Verify installed files with `verifyPackage(directory)`.

For SSM 3.8.3, the stock startup page enters `status-success` and shows
`Waiting for skill to begin...` only after its initialization callback
succeeds. The startup semaphore posts on errors as well, so it does not
distinguish success. `createSsmReadiness(getDocument)` in `ssm-readiness.js`
returns the launcher predicate for this signal. It checks the stock document
URL, internal developer mode, success class and waiting text on each read.
The caller must provide the current document from a trusted observer in the
SSM renderer. A renderer reload must replace the document supplied by the
observer, so the old success state cannot satisfy the check.

The preserved SSM main process owns the startup `BrowserWindow`. A trusted
integration in that same process can supply its current window to
`createSsmRendererObserver(getWindow)` in `ssm-renderer-observer.js` and pass
the returned observer as `observeSsmReady`. It evaluates a fixed read-only
query using Electron 1.0.1's `webContents.executeJavaScript` result callback.
Only a readiness boolean leaves the renderer. The observer checks window
identity and URL before accepting a result, discards results across navigation
or renderer failure, and drops an in-flight observation when the launcher
deadline expires. The launcher reads again just before dispatch.

The attended CLI accepts `--waiting-screen-visible` as the operator's
confirmation and uses the fixed local skill path. It performs no action
without that flag. In the attended SSM 3.8.3 study, wiring the observer into the
stock main process launched Startup 0.3.0 after reboot. Qualification is scoped
to that study configuration. The adapter uses the existing renderer and a
loopback skill request.

The default overall deadline is 30 seconds, with a two-second limit per HTTP
request. Read-only discovery can retry. The launch request is sent at most once
per invocation. A lost or ambiguous reply after dispatch returns
`launch-uncertain`, so inspect the display and process before considering another
attempt. `launch-acknowledged` means SSM returned `Status: OK`. Observation of
the robot confirms its display handoff.

From the `OpenJibo` directory, run the host test:

```sh
node --test tests/Jibo.Cloud.JavaScript.Tests/openjibo-startup-launcher.test.mjs
```

The tests execute the actual renderer query against a modeled startup document
through a legacy Electron window fixture, with ephemeral loopback servers and
the local Startup 0.3.0 files. They cover stale callbacks, foreign pages and
observer cancellation as well as the readiness gate and launch behavior.
They never connect to a robot, provider or external service. The launcher
changes no boot settings and does not install, register or stop a skill.

## Offline OOBE conversion

`oobe_conversion.py` stages the Open Jibo welcome skill and the post-ready
adapter in a detached filesystem tree laid out at the study unit's runtime
paths. It checks the pinned SSM 3.8.3 main process, mode and configuration.
Use a disposable tree and one writer. The main process candidate is generated
from the tree's original bytes. The stock configuration and `startSkill` stay
in place. Keep the backup created under `opt/jibo/openjibo-oobe` private and
use the same source revision for apply and rollback.

From the `OpenJibo` directory, exercise the offline fixtures:

```sh
node --test tests/Jibo.Cloud.JavaScript.Tests/openjibo-startup*.test.mjs
python -B tests/Jibo.Cloud.JavaScript.Tests/test_oobe_conversion.py -v
```

To stage or roll back in a detached copy that matches the pinned baseline:

```sh
python -B robot/startup-launcher/oobe_conversion.py apply "$OOBE_TEST_TREE"
python -B robot/startup-launcher/oobe_conversion.py rollback "$OOBE_TEST_TREE"
```

With setup pending, the adapter makes one durable claim per Linux boot ID
before it observes the stock waiting screen. It waits up to three minutes for
readiness and registration. After a timeout it discards the outstanding
observation. Another boot can try again while pending. When setup is no
longer pending, removing the private `pending` flag suppresses future
launches. The study displayed Welcome on two boots and restored the trial
baseline. The [Wi-Fi preview](../skills/openjibo-welcome/WIFI-PREVIEW.md) covers
local network setup. Provider enrollment is a later step.

Rollback verifies the staged files, restores the original main process, and
removes the staged welcome files and boot state. These commands operate on
files in the detached tree. A physical trial needs a separate plan for skill
registration, boot, and live rollback on the study unit.
