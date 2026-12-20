# Locate and retain diagnostic evidence

Resolve paths from the exact owning Unity project, not the shell working directory.
Let `P` be that root, `L = P/Logs/UPilot`, and `S = P/.upilot/temp/state`. Prefer paths
returned by the original operation and preserve its IDs. A report path or hash
does not by itself prove business success or resource release.

## What expires

Project `.upilot/config.json` uses `outputs.retentionDays`, range 1–365, default 3.
The policy counts local calendar days including today, not a rolling 72 hours.
For example, on November 3 a three-day policy retains completed outputs from
November 1–3; October 31 and earlier are expired. Old `logging.retentionDays`
is not read or migrated. An evidence inquiry does not authorize changing settings.

| Location under `L` | Evidence and expiry boundary |
| --- | --- |
| `upilot-YYYY-MM-DD.log`, `mcp-server-YYYY-MM-DD.log`, `McpCalls/` | Dated diagnostic logs, retained by their precise writer-owned date naming policy. |
| `Reports/Flow/suite-*/` | Suite and child Case results, events, reports and JUnit; registered after cleanup and evidence verification, managed as a whole group. |
| `Reports/Tests/<runGuid>/result.json` | Output copy of the frozen native test result, after terminal cleanup verification. |
| `Reports/Acceptance/` | Acceptance summaries after completion and cleanup verification. `Observations/` records expire from their own completed write, independently of the original operation. |
| `Reports/Smoke/`, `Reports/Quality/`, `Reports/Exports/Flow/` | Completed script reports and explicit exports. CI-hosted artifact retention is separate. |
| `Console/<session>/` | Console records, indexes and manifests after actual capture end without writer errors; active attachments/exports protect their source. |
| `Diagnostics/Profiler/` | Completed JSON/CSV and any supported comparison outputs; an active capture's referenced baseline is protected. |
| `Diagnostics/Snapshots/`, `Diagnostics/SnapshotComparisons/` | Verified capture groups and completed diff/heatmap outputs. Referenced older evidence can remain protected. |
| `Diagnostics/Dumps/`, `Diagnostics/QuickDebug/`, `Diagnostics/Tracer/`, `Diagnostics/DownloadBenchmark/` | Writer-registered completed outputs under each category. Unknown, unfinished or failed leftovers may remain for inspection. |

Artifact ownership and the original completion time are recorded in
`L/.retention/<owner-hash>.json`, with directory inventories or standalone file
hashes. Queries do not renew expiry. `completedAtUtcMs=0` holds evidence for an
unfinished attachment/export; it does not resume a task or imply success.

Active work, unverified cleanup, current Flow predecessor evidence, and older
attachments referenced by retained reports remain protected. Directory groups are
not partially aged out. Replaced file content, malformed records, unknown ownership,
unsafe paths or directory links are reasons to preserve/report, not permission to
delete by modification time. When the Flow protection provider is unavailable, the
Unity maintenance path conservatively protects `L`.

Unity schedules a background artifact sweep every 60 seconds with a five-second
budget; dated logs are cleaned at writer-defined write boundaries. CLI processes
clean their own allowed report categories. Closing the project or having no writer
activity means expiry is not a promise of immediate disk deletion. Expired links
may stop resolving; cleanup does not rewrite frozen reports to imply otherwise.

## What is not disposable output

| Location/content | Why the output-age policy does not delete it |
| --- | --- |
| `S` lifecycle, startup, restart and service-maintenance records | Authoritative operation identities and receipts. |
| `S/CompileErrors.json`, `.upilot/temp/EditorExecutionState.json` | Unity-produced compile and Editor facts. UStatus publishes the Editor snapshot through the adjacent fixed `.json.tmp` file. Only the final JSON is a recovery record. |
| `L/Flow/State/`, `S/TestRuns/`, `S/SnapshotJobs/`, `S/Tracer/` | Execution checkpoints, frozen original results, control receipts and task state. `Reports/Tests` is only an expiring copy. |
| `.upilot/temp/server/` | The only current file is `bootstrap.json`, atomically replaced at a verified handshake before ACK. Heartbeats and business work use memory. An existing `recovery.jsonl` or v4 database in either old location is left untouched and ignored. After a Server restart, use the Unity run/session ID, original report or dated logs for history. |
| `S/Updates/`, `S/AssetTransfers/`, `L/Workspaces/`, `P/.upilot/backups/` | Operation receipts, task-owned workspaces and rollback backups. Only the owning task releases its workspace. Keep frozen legacy paths for in-flight operations. |
| Project `.upilot`, user `~/.upilot` | Configuration, credentials and Agent integration backups, not diagnostic garbage. |
| `.upilot/snapshots/baselines` | Authored visual test inputs; changing them changes the test. |
| Exports outside `L`, unregistered files and historical output paths | User-owned or unknown ownership; no automatic adoption or migration. |
| Unity `Editor.log`, `upm.log`, crash data and general `Library` caches | Owned by Unity or the system, outside UPilot output retention. |

Not age-managed does not mean permanently immutable: each owning module or an
explicitly authorized user operation controls its lifecycle. Never delete state,
checkpoints or a baseline to unblock a run or make a failure disappear.

## Explicit cleanup uses the appropriate tool

The public disk-cleanup tool here is `unity_console_capture_cleanup`:

1. Preview with `dryRun=true`, `olderThanDays=0` to use the project policy, and the
   requested `keepLatest` count. Inspect `directories`, `totalBytes` and
   `confirmToken`. A preview is not approval to delete.
2. Execute only within the user's authorized deletion scope, using the same
   selection parameters, `dryRun=false` and the returned token. Keep the token
   out of ordinary logs.
3. Inspect the actual result and deleted count. Changed targets invalidate the
   preview; obtain and inspect a fresh preview instead of bypassing confirmation.

`keepLatest` preserves that many sessions ordered by capture start time before
the age filter. Candidates must have ended before the calendar cutoff, have no
capture error, be inactive and unprotected, and belong to the default Console root.
This tool does not delete every old log or report.

There is no generic `unity_outputs_cleanup` tool. Other managed outputs use their
automatic retention, or separately authorized archival/deletion after exact scope
inspection. Do not invoke private sweep methods through reflection as a shortcut.
Keep these operations distinct:

- `unity_console_capture_stop` ends an owned acquisition; it is not disk cleanup.
  `unity_console_capture_detach` releases an attachment, not ownership of its source.
- `unity_console_clear` clears Unity Console history, not retained disk artifacts.
- Queue cleanup stops tasks; Flow reset revokes execution. Neither is artifact
  garbage collection nor proof of resource release.
- Snapshot baseline updates have their own dry-run, inspection and confirmation-token
  workflow under standing authorization, without another human approval; they are
  not expired-report cleanup.

When evidence must outlive the policy, archive the required completed report and
referenced attachments to an explicitly approved destination before expiry. Retain
the original IDs, manifests and hashes and identify the archive as a copy. Do not
change active outputs, their registered completion times or authoritative state.
For capture interpretation, read [performance-capture.md](performance-capture.md);
for failures or unavailable evidence, use [diagnostics.md](diagnostics.md).
