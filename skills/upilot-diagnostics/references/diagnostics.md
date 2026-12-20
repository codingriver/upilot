# Unity diagnostics and evidence

Read [the common contract](common.md) first. Begin with a focused hypothesis, inspect
current authoritative facts, and collect only evidence needed to distinguish causes.
A query or successful capture does not establish repair, compilation or business success.

## Choose the diagnostic path

- For compile failures, retain the latest compile/write-batch identity and inspect its
  matching compiler errors and Console evidence. Disk source age or an older completed
  compile cannot certify the edited source. Use `upilot-mcp` for authorized code edits
  and its correlated compile workflow.
- For connection/version problems, inspect exact project/process/session identity and
  `workflows.md` (Deployment Freshness). Unknown or disconnected state does not
  authorize a restart, reinstall or cross-project fallback.
- For a stuck Editor, use the Hang Diagnostics procedure below before another dispatch.
- For Flow progress or a blocked executor, start with `unity_flow_status` and the
  Flow Progress And Stop Scope section below. A failed business Case does not by
  itself call for resetting the executor or restarting the service.
- Use the `upilot-tracer` Skill when method/lifecycle tracing is needed for the task,
  without another user request. Preserve configuration and bound points/events.

## Persistent Console Capture

Already accepted plans with `upilot.console_capture_start` retain executor ownership;
do not start a new plan or another Capture around them. Keep original IDs and inspect
historical cleanup/evidence through the `upilot-flow` Skill's `references/automation-steps.md`.

Use persistent capture when logs must survive long waits, Console clears, or Agent polling gaps:

1. Call `unity_console_capture_start` before the operation. For a keyed start, send `requestKey` with `expectedServerLifecycleId` from the original `unity_mcp_status.bootstrapReceipt.serverLifecycleId`. Keep that same value on retries. After a Server restart, inspect the original Unity session. Keep its exact `sessionId`, returned one-time `ownerToken`, and output directory; never write the token to normal logs or reports.
2. Run the task normally. Unity writes JSONL independently of MCP polling.
3. Call `unity_console_capture_status` for counters and write failures. For simple live tails, use the previous `nextSequence` as the next `afterSequence`. Filtered reads advance `nextSequence` to the last scanned record even when no records match; only a read that scans no record preserves the input cursor. For filtered or large captures, prefer `fromSequence/toSequence`, regex or keyword filters, and continue with the returned `continuationToken`; keep the first page's stable snapshot and report `totalMatchCount`, scan range/count, elapsed time, and index status.
4. Call `unity_console_capture_stop(sessionId, ownerToken)` for the capture owned by this task when it ends, including failure paths. For necessary current-project recovery of an unknown or another task's capture, inspect the exact session and use `forceStop=true` under the effective capture-force-stop scope and standing authorization, without another human approval. Preserve and verify its evidence.
5. Use `unity_console_capture_list(activeOnly=true)` when only the active-session summary is needed; the response reports `activeCount/returnedCount`. Do not combine it with `includeActive=false`, infer ownership from a list entry, or stop recovered/unknown sessions; package acceptance blocks on them instead of stopping them.
6. Use `unity_console_capture_attach` and `unity_console_capture_detach` for a fixed, read-only range of another capture. Detach never stops or adopts the source; paginate an export with the same attachment request key and continuation token.
7. Cleanup is two-phase: call `unity_console_capture_cleanup(dryRun=true)` first, inspect the returned directories, then pass its `confirmToken` with the same conditions and `dryRun=false` only when deletion is authorized.

Default captures belong under `Logs/UPilot/Console/<timestamp>_<title>/`. Keep raw Console capture separate from domain-specific reports such as battle smoke-test reports. Prefer a project-relative custom path; do not set `allowOutsideProject=true` unless the user explicitly needs an external directory.

`unity_upilot_acceptance_run` manages its own acceptance Capture requirements and structured hashed report. It blocks on an active Capture with another or unknown owner; do not wrap it in another persistent capture.

## Hang Diagnostics

For AI-requested Bridge/Server restarts, first read `safety.md` (AI Service Maintenance).
Use `unity_service_restart` for explicit restart requests and verify the live project,
Server and Bridge identities in `aiServiceMaintenance`. Hard stop does not require EditMode.
The total deadline defaults to 120 seconds (UI range 30–600); accepted requests keep their original deadline. Ordinary restart reuses the current authenticated bootstrap receipt and original deadline. Health is diagnostic only, defaults to one check every 20 seconds after completion, and never triggers stop/start, installation or readiness changes;
an interrupted response is not permission to resend or replay business.

- If Unity stops pumping commands, call `unity_hang_status` before retrying or restarting it.
- On Windows, use `unity_hang_capture` before restart when a dump is needed. It accepts `dumpType=mini|heap|full`, verifies the exact main Editor identity, estimates dump size, and preserves at least the effective `reserveBytes` (minimum 2 GiB). An insufficient-space preflight must report `dumpAttempted=false`; after capture, confirm the path, bytes, SHA256, `reserveMaintained=true`, and `processTerminated=false`.
- A capture may return `terminal=false` with `captureId` and
  `waitWindowElapsed=true`. Retain the original `captureId` and observe it with
  `unity_hang_capture_status(captureId=...)` until terminal; do not request another
  dump to extend the wait. Check the terminal error or verified dump fields, not
  merely the existence of a path. Dump completion never authorizes Editor restart.

## Runtime Diagnostics

- Use `unity_navmesh_status`, `unity_navmesh_sample`, and `unity_navmesh_triangulation_summary` for read-only navigation diagnosis. Treat `registrationMatrixSource=surfaceTransform-inferred` as inferred evidence, not an authoritative registered matrix.
- For bounded Profiler captures, telemetry and baseline comparisons, read
  [Performance capture](performance-capture.md).
- Use `unity_texture_importer_patch` only as `dryRun=true -> inspect -> confirmToken -> dryRun=false`; application requires project write access and reimports the asset.
- Use `unity_screenshot_pixel_stats` or `unity_screenshot_compare` for structured PNG acceptance under the current Unity project; they return statistics and hashes, not raw pixels.

## Acceptance Evidence

- For output locations, expiry and archival boundaries, read
  [Evidence retention](evidence-retention.md). A missing expired report is not a failed run.
- During polling, use incremental status, log, and report APIs instead of repeatedly reading complete outputs.
- For Profiler out-of-process (OOP) acceptance, do not automatically invoke `ShowProfilerOOP` without a verified, non-blocking, closable launch fixture with exact process identity, or guess command-line launch arguments. Identity observation is not a process start/stop cycle. Read `safety.md` before this workflow; retain abandoned results unless a new attempt is needed by the active task and consistent with explicit user restrictions.
- Use `unity_snapshot_capture` for capture; Snapshot v1 exposes `syncMode=sameFrame` and `completionPolicy=allOrNothing|bestEffort`.
- Use exact IDs from `unity_camera_list` for multi-Camera or depth capture. Depth v1 supports Built-in/URP Raw Depth and Linear Depth Float EXR with optional PNG preview; HDRP is unsupported.
- GameView Snapshot is PlayMode-only, Display 0, Color-only final composition. Camera and GameView are offscreen-capable while Unity is minimized; SceneView and EditorWindow fail fast when minimized.
- For EditorWindow acceptance, prefer `unity_verify_window` and use `windowMatch`
  as the target-window fact. `windowDiagnostics` describes UPilot windows/layout;
  it does not prove a third-party window is absent.
- Resolve SceneView/EditorWindow targets with `unity_editor_windows_list` and pass the exact Unity `instanceId`; never select an operating-system window by title. SceneView evidence also requires exact `UnityEditor.SceneView`, a completed Repaint, `includesSceneGui=true`, and `includesHandles=true`; report the repaint sequence and timestamps.
- Trust a visual artifact only when `acceptedAsEvidence=true`, `pixelSourceVerified=true`, and `occlusionSensitive=false`; report its project-relative path, bytes, dimensions, SHA256, capture API, Unity PID/HWND, foreground/minimized state, degradation, and original error.
- Snapshot baselines live under `.upilot/snapshots/baselines`. For needed updates, use `unity_snapshot_baseline_update` dry-run -> inspect -> apply with the returned current-state `confirmToken` under standing authorization and effective runtime scope, without another human approval. Never replace a baseline merely to hide a failing comparison. Use `unity_snapshot_baseline_compare` for pixel-difference ratio, SSIM, and diagnostic diff/heatmap artifacts.
- For Shader failures, use `unity_shader_inspect` / `unity_shader_check_errors`
  before broad Console searches or manual reimports; they expose Shader-specific
  import, support, dependency and compiler-message evidence.

## Flow Progress And Stop Scope

On the confirmed project, query `unity_flow_status(detailLevel="summary")` for
Runner/MCP/C# Flow progress without initializing or repairing the executor. Retain
Batch, Suite, Case and Step identities. `finished` includes unsuccessful outcomes;
an active loop/branch can have `stepProgress.totalKnown=false`. Inspect `initialized`,
`busy`, `requestPending`, `responsibility.executionBlocked` and
`responsibility.blockingReason`;
use `detailLevel="full"` only for the source/Case rows or faults needed to diagnose.
An idle queue or a terminal business failure does not prove an executor fault.

Use the smallest action matching the user's intent and current authorization:

| Intent | Entry and scope | Cleanup and lifecycle effect |
| --- | --- | --- |
| Observe Flow progress | `unity_flow_status` | Read-only; neither resumes nor repairs work. Optional IDs filter the current retained snapshot, not history. |
| Normally cancel a Flow run | `unity_operation_cancel` for the original MCP Operation; retain the original Runner/C# cancellation entry for those clients | Owner-managed termination/Finally/cleanup under original budgets; a cancellation acknowledgement is not verified release. |
| Force-stop/reset all project Flow within existing authorization | `unity_flow_reset(expected=<original resetTarget>, reason=...)` | Includes other chats' Flow work, skips business Finally/Cleanup, does not roll back edits or stop NUnit; Flow reset generation changes, service lifetime does not. |
| Soft-stop selected or all project tasks | `unity_queue_cleanup` and its preview/apply contract | Cooperative bounded stopping under the queue grant; `force_clear_all` is still soft stop. Unsupported or unfinished physical work remains visible. |
| Restart UPilot Server/Bridge | Explicit `unity_service_restart` request with verified identities | Project-wide activity is invalidated and service lifetime changes; it skips business cleanup and does not restart Unity. |
| Restart Unity Editor | Standing task authorization when recovery is needed; verify the exact Unity process and preserve needed Hang evidence first, without another user confirmation | A process restart following project save/dirty-scene rules; never implied by Flow reset or UPilot restart. |

Using UPilot supplies standing action authorization for needed current-project
recovery; an explicit diagnosis-only/read-only restriction stays read-only.
Before Flow control/reset, load `upilot-flow`'s `references/flow-run-control.md` for
authorization scope, identity checks, original receipts and result interpretation.
Use standing authorization without requesting an initial reset grant or repeated
confirmation, including when service maintenance failed. Honor explicit restrictions
and effective runtime grants under that guide. Reset eligibility is
not proof that reset is needed. Do not substitute service restart when a Flow reset
is rejected, automatically replay an uncertain action, or use a fresh target to
bypass identity mismatch. None of these acknowledgements proves that synchronous
Unity code has stopped or every external resource was physically released.

## Queue Inspection And Cleanup

- Current tasks belong to the Unity project and service lifetime, not to a chat. Closing an AI chat is not a stop signal. Inspect with `unity_queue_cleanup()`; missing, stale or disconnected data is not an empty queue.
- Advanced Settings provides **查看当前任务队列**, **软停止全部任务**, and **硬停止全部任务并重启 UPilot…**. Human-confirmed hard stop does not require the AI grant. It affects every chat in this project, skips user cleanup, clears activity and restarts Server/Bridge, not Unity; history and project assets remain.
- `aiQueueCleanupAllowed` is the independent soft-stop grant in **设置 → 用户设置 → Agent 授权**, enabled by default and shared by the current OS user's projects. Never change it through files, reflection or UI automation. Preview an exact target/action/reason, then apply the same request with `confirmToken` and `expectedProjectPath`. It grants no service restart permission.
- A finite task ends once: queued → running → ending → succeeded / failed / stopped / timed_out / aborted. Duplicate stop returns `ok=true, changed=false`, with `ending` or `not_found`. Missing/already-ended tasks are normal results; project, permission and parameter errors remain errors.
- Soft stop has one fixed deadline. Repeated stop, polling and reconnect do not extend it. Cleanup failure or expiry ends the task without recovery, administrative release or proof-of-release prerequisites. Unknown outcome is aborted, never success. Verified compilation and authoritative test success remain required to claim acceptance.
- `force_clear_all` is the existing bulk **soft** stop route, not physical termination. Keep its original requestId and observe `force_clear_status`; do not replay uncertain dispatch. Unsupported cooperative stops and failures are explicit, not silently reported cleared.
- AI hard stop uses an explicit `unity_service_restart` request. Soft-stop failure, timeout and unsupported targets retain their original outcome without triggering maintenance.
- Every actual UPilot service restart creates empty activity on both sides. Never restore previous tasks, observers, WriteBatches or Finally from history. Ordinary network reconnect and normal Domain Reload retain the same lifetime/deadlines, not a new global reset. Old IDs are not active tasks; late callbacks cannot change terminal results or reinsert old work.
- Hard stop does not wait for queue idle, EditorReady or user Finally. It does not switch PlayMode, compile, save scenes, delete history or restart Unity. Unity synchronous code already running cannot be preempted; report actual engine/external-resource busy state separately from queue reset. Default maintenance deadline is 120 seconds (UI range 30–600); observe the original maintenance identity, never retry an uncertain restart.
- Cleanup logs must omit ownership/confirmation secrets. Duplicate not_found/ending is not an error. Report queue reset and service restart results separately; accepted is not completion.

## Screenshot completion and paused inspection

For a quick file use `unity_fast_capture`. Retain the returned Task and reserved
`outputPaths`. Check `unity_task_status` for completed files or use `unity_task_cancel`
on that Task and verify cleanup. A reservation alone proves no save. Busy or occupied
paths do not queue a retry.

For Snapshot the 10-second execution budget starts at acceptance. `waitMs` limits
observation only. In pause, keep the original job and exact window identity. Verify
`pixelSourceVerified`, `acceptedAsEvidence`, occlusion, cropping and release before
using the image. Frame Debugger events explain one frame. Measure performance in a
separate Profiler run after stopping the original debugging session and checking cleanup.
