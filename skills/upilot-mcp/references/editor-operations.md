# Unity Editor operations

Read [the common contract](common.md) before connected operations. This reference
owns the write-batch, compilation and persistent-edit procedures. Native tests and
builds have their own [reference](native-tests-builds.md).

## Component changes in Play Mode

Use `unity_component_get` with an exact instance and component index, then `unity_component_modify` with serialized property paths. During play or pause only runtime scene instances can be changed. Require `runtimeOnly=true`, `persisted=false`, `readbackVerified=true` and inspect the actual changes. Exit discards these runtime edits. In Edit Mode the tool records Undo and marks the scene dirty without saving it. On failure inspect `outcome`, `stateObserved` and `sideEffectsMayHaveOccurred`. Read the original component before deciding on further writes. Never replay an uncertain commit.

## Capability Rules

- Follow common capability discovery first. When an exact tool is registered and callable but not injected, use `unity_tool_call` with its documented arguments.
- Refresh the MCP client after tool registration or optional-feature changes.
- For reflection, Eval, dynamic types or persistent handles, read [execution-tools.md](execution-tools.md). It owns request shapes, backend limits, session cleanup and request diagnostics.
- For Unity Editor operations, prefer an available UPilot semantic tool. Consider local scripts, menu execution, reflection or UI automation only after targeted discovery confirms the dedicated tool is unavailable or its call fails. Report the fallback reason; denied admission and uncertain effects cannot be bypassed through another route.
- Do not repeatedly fetch the full tool list. Use `unity_tools_find` for targeted discovery.

## Writes And Validation

- Inspect the exact target before persistent or destructive work; apply the fresh readiness checks in [common.md](common.md).
- Treat Unity as the sole producer of Editor/compile facts and the MCP Server as the ordered latest-snapshot store. Expect fresh persisted snapshots immediately before a compile request (`compile_queued`), at compiler start (`compiling`), at compiler callback completion (`compiler_finished`, non-terminal until verification), immediately before Domain Reload (`domain_reload_starting`), immediately after reconnect (`domain_reload_recovered/verifying`), and after persisted error verification (`completed|failed`). Missing lifecycle evidence means unknown/recovering, not success.
- `isCompiling=true` alone does not establish a new compile phase or identity. If the lifecycle snapshot still describes an earlier terminal, wait for matching lifecycle evidence; do not reuse its successful result. A Unity heartbeat's empty pending field cannot clear a Server-owned unresolved write batch.
- Retain the current compile identity and terminal timestamps before C# or assembly-related disk writes; an old `completed` snapshot does not cover later edits.
- Immediately after saving one batch of C#, asmdef, asmref, or rsp writes, call `unity_write_batch_register(paths, compileWhenEditMode=true)` once and retain the server-derived `writeBatchId` and `writeBatchCreatedAt`. Do not invent or reuse a previous batch identity, or register once per file.
- For deletions, include the absent paths in `deletedPaths`; represent a move as the existing destination in `paths` and the absent source in `deletedPaths`. Pure deletion uses `paths=[]`. Registration does not delete/move files; existing writes must still exist and all paths remain restricted to the project/local UPM roots. Retain the returned merged change manifest/hash for diagnosis and compatibility, not historical-version acceptance.
- When that batch is registered during PlayMode, pause, or a mode transition, do not call `unity_sync_after_disk_write` or compile tools. Use the supported mode-control tool to exit PlayMode when needed for compilation under standing task authorization, without asking the user again; honor an explicit no-mode-change restriction. The Server holds the authorized batch in memory within its original 600-second budget and resumes its safe-compile workflow after a fresh authoritative EditMode snapshot arrives; observe the same batch and do not add a separate sync.
- Do not manually start a second sync or compile for an automatically authorized batch. Query `unity_write_batch_status(writeBatchId)` for its correlated terminal evidence. A newer latest compile snapshot does not replace that batch result or establish its failure.
- Use `unity_sync_after_disk_write` followed by one `unity_safe_compile_and_wait` only for explicitly manual flows without automatic batch authorization. If sync with `triggerCompile=true` returns `ok=true/status=compiling`, do not repeat it; observe through `unity_safe_compile_and_wait`, following its `stage`, `nextAction` and structured error. Use `unity_compile_wait` plus `unity_compile_errors` only to observe a compile that must not be triggered or attached through the safe workflow; idle state alone is not acceptance.
- Automatic rounds fix membership before Refresh after a fixed 500ms settle window and actively request one incremental compile, never a Clean Build or foreground focus. Later registrations go to the next round even before `compilationStarted`; busy compilation leaves saved registrations waiting. Preserve batch IDs and original 600-second deadlines. Canceling/expiring one member, including the owner, does not cancel other members or interrupt Unity compilation.
- That 600-second total includes queueing and waiting for EditMode. Perform a needed mode transition within the original workflow; expiry cannot establish compile success or renew the batch. Queries, reconnect and duplicate registration do not renew it.
- Query the original batch and require `correlationVerified=true`, `errorsVerified=true`, its persisted verified compile identity and `lastCompileVerifiedAt >= writeBatchCreatedAt` (verification gate, not membership boundary). `compileOwnerWriteBatchId` and `compileMemberWriteBatchIds` identify a shared fixed round; membership alone does not prove success. Preserve raw Unity `terminalSnapshot` owner identity. The result means that round processed the batch request, not that the historical saved version independently compiled; hashes are diagnostic only. Legacy records without membership retain single-batch rules. `lastCompilerFinishedAt` or an old terminal alone is not acceptance.
- Treat envelope `ok` as protocol/tool success only; an observed compiler failure may be `ok=true/status=failed`. Decide the business result from phase, terminal verification, identities, timestamps, and structured errors.
- After compilation, read `unity_compile_errors` and relevant `unity_console_search_logs` results before editing again.
- Never claim the latest code was compiled from a historical `completed` state, an unchanged completion timestamp, or the absence of immediate Console errors.
- Never use external compilers (`csc.exe`, `mcs`, `dotnet build` or external Roslyn) to validate Unity C# changes. They cannot establish Unity's platform/define/asmdef and response-file compilation result; use Unity's correlated MCP compilation evidence.
- Never invoke Unity batchmode `-executeMethod` or `-runTests` from the shell to bypass the MCP pipeline. Route native tests through `unity_test_run` or the project's authorized acceptance workflow.
- Never substitute shell-based log searches for `unity_compile_errors` or `unity_console_search_logs`; plain logs lack their correlated verification evidence.
- Compile only after C# or assembly-related changes. Do not compile again when no code changed.
- `unity_compile` already forces one incremental script-compilation request (`AssetDatabase.Refresh` + `RequestScriptCompilation`); it is not a Clean Build and cannot bypass a disconnected Bridge, PlayMode, an active compile, or stale Editor state. Prefer the correlated write-batch workflow after code changes.

For other long-running work, use [workflows.md](workflows.md) (Observe By Original
Identity). Report phase changes, errors or suspected-stuck state rather than every
poll, and preserve the original task and cleanup deadlines.

## Asset copy and move

Use `unity_asset_copy` or `unity_asset_move` after inspecting exact sources,
destinations and related unsaved changes. Supply one `sourcePath`/`destinationPath`
pair, or a nonempty `items` list, never both:

<!-- mcp-example: unity_asset_copy -->
```json
{"items":[{"sourcePath":"Assets/Source/Example.mat","destinationPath":"Assets/Target/Example.mat"}]}
```

Only canonical project `Assets/...` paths are accepted. The imported destination
parent must already exist; destination assets and their `.meta` must not exist.
There is no overwrite, parent creation, parallel transfer or dependency graph clone.
Overlapping paths, direct `.meta` targets and linked/escaping paths are rejected.
Do not implicitly save user changes to satisfy preflight.

Move preserves each GUID; copy must receive a different GUID after Unity refresh.
Asset contents and references are not rewritten: even references between copied
assets can still point at the originals. Verify each result's paths, GUIDs and hashes.
The batch runs sequentially; a failed item stops later items and does not roll back
earlier completed items. `saved` or `changed` alone does not establish `verified`.

Retain the original transfer `batchId`, `receiptPath` and per-item states. This ID
is neither WriteBatch nor `unity_batch_results` input. On interruption inspect that
receipt and actual assets; never replay an uncertain transfer. Refresh completion
does not prove compilation, and the tool reports `compilationVerified=false`.
For moved/copied C# or assembly inputs, register the saved destinations and absent
sources using the correlated WriteBatch procedure above; observe that original batch.

## Known modal commands

When a semantic tool is unavailable and an authorized menu or Editor command is
the supported route, `unity_menu_execute` and `unity_editor_execute_command` accept
`expectedModal`. Use the exact known dialog title, complete distinct button labels
and one chosen button from that whitelist; these must match the authorized action.

<!-- mcp-example: unity_menu_execute -->
```json
{"menuPath":"Example/Run approved operation","expectedModal":{"title":"Confirm example operation","buttons":["Continue","Cancel"],"clickButton":"Continue"}}
```

The example is a request shape, not an existing menu or permission to accept a dialog.
Unknown or mismatched dialogs remain unresolved. If a response returns `commandId`
with modal observation, query `unity_operation_get(commandId=...)`; retain the original
command and its deadline. `actionPosted` is not proof that the dialog closed or the
business operation succeeded. Check `commandReturned`, terminal state, errors and
the requested effect. Do not repeat the command to get a fresh observation window.

## Configuration CSV

- Use `unity_config_csv_get` for targeted records and trust its detected encoding, newline, delimiter, header, column-count, and key-uniqueness metadata.
- Use `unity_config_csv_patch` only as `dryRun=true` -> inspect -> apply with the returned `confirmToken` under standing authorization and effective runtime permissions; no separate human approval is required.
- Supply `expectedValues` when known and verify target values plus the reported non-target byte preservation after apply.

## Focused Reliability

For native test discovery, exact selectors, original-run observation, package acceptance
and standalone builds, read [Native tests and builds](native-tests-builds.md). Keep Flow
business orchestration in `upilot-flow`; do not broaden a targeted native run to a full suite.

- `unity_prefab_patch` supports one ordinary non-nested prefab, one unambiguous child/component and supported existing value fields. Use `dryRun=true`, inspect old/new values and hashes, then apply under standing authorization with the returned confirmToken and identical request, without another human approval step.
- Prefab patch v1 rejects an open target Prefab Mode, model/variant/nested prefabs, component/array structure changes, object-reference changes and numeric enums. It creates a temporary candidate only on apply, verifies the reload and preserves a backup; recovery is conditional on current asset/meta hashes. It is not a transaction over user callbacks.
- Use `unity_scene_summary` before fetching a full hierarchy. Honor node/time/example budgets and `coverageComplete`/`truncationReason`; partial counts describe visited nodes only. Native per-node Unity API calls are not preemptible.

## User Agent Authorization

- **设置 → 用户设置 → Agent 授权** stores the queue-cleanup grant and finite automation scopes in `~/.upilot/settings.json`, shared across the current OS user's projects. Missing preferences enable queue cleanup and the complete current catalog. Preserve explicit saved choices, including an empty scope set; saved selections do not expand with future catalog additions. Legacy project authorization fields are ignored without migration; the Agent page links to the user authorization settings.
- Permission edits, select-all, clear and restore-default actions remain drafts until **保存设置** succeeds with verified readback. Select-all grants only the current catalog IDs/hash/version; future catalog items remain disabled. Never self-enable these grants through files, reflection or UI automation.
- Using UPilot supplies standing action authorization without separate human approval. Continue to verify project identity, preview/confirmToken and runtime admission for each operation. A saved empty scope set remains an effective runtime limit; it does not create another conversational approval step. Needed mode operations use standing task authorization and their actual tool admission rules. Check project write access separately. Service maintenance verifies the exact authenticated project, Server process and Bridge session.
- Full authorization never covers unknown dialogs, cross-project/process actions, external publishing or ambiguous business UI. Preserve `block` scene policy; `autoSave` creates `Assets/UPilotAutoSave_<number>.unity` for unnamed scenes and `ignore` deliberately discards changes. For ownerless Capture recovery, require the relevant enabled scopes plus exact `sessionId`, force-stop one session at a time, and verify manifest/summary/hash evidence without deleting it.

## Identity and partial results

Preserve UInt64 object identifiers exactly. Use decimal strings for IDs beyond the
safe integer range. Keep scene handles, runtime object IDs and persisted asset
GUID/local file ID pairs separate. Re-resolve targets after a scene or domain change.
For a batch inspect each item and the original operation's terminal evidence before
reporting which edits took effect. Check scene dirtiness and the chosen save policy.
For PlayMode and paused component edits inspect `runtimeOnly`, `persisted`,
`readbackVerified` and actual changes. Preserve partial or unknown outcomes without replay.
