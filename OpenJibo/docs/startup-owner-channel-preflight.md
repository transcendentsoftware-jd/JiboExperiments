# Read-only owner-channel preflight for the detached 1.9.2 lab

Run this in the same Linux process namespace as stock SSM and its skill host.
Use the SSM-side owner-channel process and a stock skill-host process known
to use the same launch account. Select their PIDs through the lab's existing
read-only process inspection. Use the absolute, canonical directory from the
reviewed lab configuration for the owner listener. If the directory or either
process is absent, record the check as pending and use the lab's normal
permission rehearsal before using a signed offer.

From the repository root, run the helper using those three local values.
Run it under the same credentials and filesystem view as both target processes.

```sh
node OpenJibo/scripts/bootstrap/check-owner-channel-preflight.cjs \
  "$ssm_owner_pid" "$skill_host_pid" "$owner_directory"
```

Exit `0` and `directoryAndProcessOwnersCompatible: true` mean the two process
credential snapshots agree with the owner and mode checks in the shared Unix
socket module. The directory grants the owner write and search permissions,
and the caller verified directory traversal using matching credentials.
Exit `2` means preserve the redacted result and resolve the
permissions check before using a fresh signed offer. If the processes use
different accounts, keep the existing private directory mode while reviewing
the lab transport. The helper only reads process and directory metadata. It
returns booleans and does not print the PIDs, account IDs, or directory path.

The helper was exercised on detached Linux and the study image's stock ARM
Node 4.1.2 and embedded Node 5.10.0. The fixture covered same-account admission,
distinct-account refusal, nonprivate directory refusal and repeated-PID refusal.
Both stock runtimes also refused private directories with mode `0500`
(missing write) and `0600` (missing search).
Record the native 1.9.2 permissions and signed rollback evidence separately.
The preflight reads metadata, checks search access, and leaves socket admission, skill navigation and
waiting-screen recovery to the signed trial. [Draft trial checklist](https://github.com/transcendentsoftware-jd/JiboExperiments/pull/356)
