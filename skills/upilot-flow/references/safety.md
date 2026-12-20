# Safety And Recovery

## Before Writes

- Verify the connected project.
- Inspect the exact scene, object, component, asset, prefab, package, or file.
- Confirm whether persistence is required.

## User Agent Authorization

- Using UPilot supplies full standing action authorization to choose Skills and execute
  the tools needed for the current project and task, including mode transitions,
  compilation/Domain Reload, bounded tracing, scoped tests/builds, Flow reset, queue
  cleanup, service maintenance, Editor recovery and package updates. Do not request
  initial or repeated user authorization or per-action human confirmation. Honor
  explicit user limits and revocation. Saved runtime permission switches remain
  independent: inspect effective values and report denials without self-enabling or
  bypassing them.
- Queue cleanup and finite automation scopes are saved in **设置 → 用户设置 → Agent 授权**, backed by `~/.upilot/settings.json` and shared by the current OS user's projects. Missing preferences enable queue cleanup and the complete current catalog. Preserve explicit saved choices, including an empty scope set; a saved selection does not expand when the catalog grows. Old project authorization fields are ignored without migration.
- Edits, select-all, clear and restore-default actions take effect only after verified **保存设置**. Select-all records the current catalog IDs/hash/version and does not enable future additions. Never self-enable authorization through files, reflection or UI automation.
- Every use still verifies the exact current project and target and retains the operation's preview/confirmToken and runtime admission requirements. User-wide storage does not authorize actions spanning projects. Project write access remains a revocable project-level grant. Automation select-all does not override it.
- A saved empty automation scope set remains an effective runtime limit. Needed EditMode/PlayMode/pause transitions use standing task authorization and supported tool admission without another user confirmation. Preserve the dirty-scene policy and Capture ownership requirements.

## Timeouts

1. Call `unity_mcp_status`.
2. Inspect `unity_operation_list` or task status for phase, elapsed time, last progress, and suspected-stuck state.
3. Treat `waitWindowElapsed=true/terminal=false` as non-terminal and continue polling until completion or `jobTimeoutAt`.
4. If the Editor is not pumping, call `unity_hang_status` and collect `unity_hang_capture` before restart when evidence is needed.
5. Retry once only if the operation is idempotent and non-destructive.
6. Stop when Unity is disconnected, connected to the wrong project, or still stuck after the bounded retry.

## Controlled Deployment Refresh

- Missing runtime/source identity is insufficient evidence to restart anything. First
  retain the endpoint, exact project, Server/Unity process identities and the evidence
  supporting a suspected mismatch; use the Deployment Freshness workflow.
- Before a refresh, inspect current tasks, tests, `unity_operation_list` and
  `unity_console_capture_list(activeOnly=true)`, including known pending compile/write
  batches. If work is in flight, ownership is unknown or the state cannot be observed,
  stop and report the specific blocker, except for the explicitly requested
  `unity_service_restart` route described below. Do not cancel tasks or stop another Capture to
  make the deployment check pass.
- Select only the affected component under standing task authorization and require a
  maintenance window that does not interrupt other work. A Server-only change does not
  require restarting Unity. Changed Bridge code uses the correlated Unity compile/reload workflow;
  do not invent an unconditional "restart both" step or recompile unchanged C#.
- After refresh, revalidate project identity, connection, changed component identity and
  a real read-only call. Preserve old task/run/operation IDs for observation. Neither
  reconnect nor a new PID permits replaying a previously sent start.

## AI Service Maintenance

- Read `unity_mcp_status.aiServiceMaintenance`. The current authenticated project admits explicit restart requests by default, subject to valid configuration and exact project, Server process and Bridge session identities. An older running Server may still enforce its legacy grant.
- An explicit `unity_service_restart` can interrupt active work and skip user Finally/Cleanup. It can run during PlayMode or compilation without changing Unity mode. Report interrupted work separately from the restart result.
- Call `unity_service_restart` with the original exact expected identities and a fresh maintenanceId. Both `target=bridge` and `target=server` now mean complete UPilot reset plus Server/Bridge restart. Neither restarts Unity, compiles, saves scenes, installs updates or deletes history.
- A plain restart uses `restartMode="hard"`. Pass `restartMode="soft"` only for an explicit soft restart request and only when that parameter is in the registered tool contract. Soft restart waits for existing work to finish naturally under the original deadline; do not cancel tasks or switch to hard mode to make it proceed.
- Human-confirmed **硬停止全部任务并重启 UPilot…** uses the local Unity manager, including when MCP is disconnected. It affects every chat's current-project tasks and skips user Finally/Cleanup. Queue activity is invalidated first; reports are best effort and cannot block reset.
- Failed, timed-out or unsupported soft stops retain their original result. Restart only for an explicit request.
- The accepted maintenance deadline defaults to 120 seconds, configurable from 30 to 600 seconds in the UI. It covers every phase and cannot be renewed by polling, settings changes or duplicate requests. Completion uses exact authorized process/entry/port evidence, old-process exit, the authenticated new connection and its matching bootstrap receipt. Health and cached observations are outside this decision; they cannot trigger another stop/start, repair, or installation. Do not replay side effects.
- Accepted is not completion. Observe the original maintenance identity after reconnect; report queue reset and service restart separately. Only report queue invalidation when reset is confirmed. A soft timeout never escalates automatically. If reset already occurred, a later failure cannot restore the queue. Do not auto-retry or kill Unity. A new PID is not proof that edited source was loaded.
- All service startups establish empty active state; retained logs/reports are not recovery input. Ordinary reconnect or normal compile/PlayMode Domain Reload is not a service restart and does not extend existing deadlines.
- Restarting Server cannot interrupt arbitrary synchronous Unity main-thread code. Physical engine/external busy state must remain visible even when UPilot queues are empty. A fully hung Unity editor may not process its button; this workflow does not add automatic Unity termination.
- A Server predating this contract needs a deployment refresh when required by the current task; no separate user authorization is needed. Follow the supported refresh workflow and runtime gates; do not bypass unavailable tools or failed admission with shell/reflection.

## Unity Editor Recovery

- Restart the Editor only when current-task evidence shows recovery or a clean process
  is needed. No separate user instruction or confirmation is required. First inspect
  Hang/status evidence, exact project and main Editor process identity, active work and
  unsaved changes. Retain original operation IDs and needed evidence.
- Use the supported recovery route and existing save/dirty-scene policy. Preserve
  unsaved work; a blocked save or unknown dialog remains a concrete blocker, not
  permission to discard changes or kill an unverified process. Honor explicit no-restart
  and read-only restrictions and effective runtime grants.
- Observe the original recovery, then reverify project, process, connection and
  readiness. Report interrupted tasks and unverified resources; never replay old work
  automatically or restart repeatedly to renew a deadline.

## Coordinated Package Update

For package upgrades needed by the current task, `unity_upilot_update` also requires the existing
project write access and exact project, Server and Bridge
identities. It is a coordinated package-update request, not the hard-stop maintenance
exception: require stable EditMode and no active execution, test, build, Capture or
compile/write-batch work. Never clear another task to make update admission succeed.
Retain the fixed update ID and query `unity_upilot_update_status` after reconnect;
neither status observation nor a missing response authorizes another stop/start.
See `workflows.md` (UPilot Package Update) for version/source support and completion
evidence. An unavailable update tool is not permission to bypass it through shell,
reflection or generic package installation.

## Profiler Out-of-Process Acceptance

- A Unity 6 acceptance attempt using `ProfilerWindow.ShowProfilerOOP` blocked the main Editor without establishing a manageable Profiler process. Treat this as an observed workflow risk, not proof that every Unity version has the same fault.
- Before automatic OOP launch, require a verified, non-blocking launch fixture that identifies the exact Profiler process and can close it safely. Without that fixture, do not invoke `ShowProfilerOOP` or guess command-line arguments as a retry.
- Report read-only process/session identity observations separately from actual process start/stop cycles. Observing an unchanged main session does not satisfy a requested cycle count.
- Do not resume cancelled or abandoned acceptance merely because a TODO or this reference describes it. Retain its unexecuted/abandoned result unless it is needed by the active task and consistent with explicit user restrictions; never report an unexecuted attempt as passed.
- If an attempted launch blocks the Editor, follow the existing Hang diagnostics: inspect `unity_hang_status`, preserve the exact main-session identity, and collect `unity_hang_capture` when diagnostic evidence is needed. Use the Unity Editor Recovery procedure above if recovery is needed, without another user confirmation.
- These limits concern OOP process-lifecycle acceptance, not ordinary authorized `unity_profiler_capture_start/status/stop` data collection.

## Compile

- Compile only after code or assembly changes.
- Register assembly-related disk writes immediately. Do not invoke sync or compile in PlayMode. Exit PlayMode through supported tools when needed for compilation without asking again; the same write batch resumes automatically only after Unity reports authoritative EditMode.
- Read structured errors before editing.
- Compile verification must come from Unity's Roslyn pipeline. External compilers (`csc`, `mcs`, `dotnet build`) differ in defines, asmdef references, and assembly injection — do not treat their results as compile evidence.

## Configuration CSV

- Read with `unity_config_csv_get` before modifying.
- Patch only through `dryRun=true`, preview inspection and `confirmToken` apply under standing action authorization and effective runtime write permission; honor explicit user restrictions without adding another approval step.
- Verify the tool reports unchanged encoding, newline style, column count, and non-target bytes.

## Reflection

- `unity_reflection_call` may invoke arbitrary state-changing methods, requires project write access, is non-idempotent, and must never be retried automatically.
- Inspect the exact type, method, target instance, and arguments before calling it. Use `unity_type_exists`, `unity_reflection_find`, or a dedicated semantic tool for read-only discovery.
- Choose the `unity_reflection_call` request shape before execution: structured `typeName` + `methodName`, or one bounded `expression`. Never fall back between the two engines after a real call because the first attempt may already have side effects. Add a stable compiled helper for repeated or multi-step logic.
- `csharp_eval`, `reflection_emit_type`, and `execution_session` require write access and are non-idempotent. Budget failure and runtime exceptions do not roll back side effects. Never retry automatically.
- Close every persistent execution session in success and failure paths. Treat handles from an earlier Domain Reload as expired; never substitute a similarly named object.

## Current restart evidence

Current Manager diagnostic projections use schema 6 in
`.upilot/temp/state/server-restart-v6.json` and `server-restart-history-v6.json`.
Only the owning global FSM commits service state; diagnostics do not complete operations.
Older diagnostic schemas and unfinished implementation records are not read, migrated,
expired, resumed or replayed. Their original files remain on disk.
Normal Domain Reload retains the current operation, original monotonic deadline and
action receipts. A restart can continue its undispatched launch only when the same
operation, project, lifetime, Editor process, stop/reset receipts and frozen launch
specification match. A dispatched launch is observed once, never repeated.
Missing/conflicting evidence cannot authorize another launch. Health and deployment
observations are not completion gates. Server and Bridge require the paired readiness
contract; incompatibility has no Health fallback or automatic reinstall.
