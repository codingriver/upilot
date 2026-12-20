# Tool Routing

Use the narrowest tool that matches the request.

| Intent | Prefer |
| --- | --- |
| Connection/project identity | `unity_mcp_status` |
| Tool discovery | `unity_capabilities_get`, `unity_tools_find`; if the exact registered tool is not injected, `unity_tool_call` |
| Editor readiness | Use `unity_mcp_status` to observe. `unity_ensure_ready` can automatically exit PlayMode. Use `requiredEditorMode="any"` for mode preservation, then inspect `ready`, `contextAuthoritative`, `contextStale`, `executionState`, `blockedReason` and `nextAction` |
| Quick screenshot | `unity_fast_capture` reserves paths. Follow the original `taskId` via `unity_task_status` to verify saving |
| Compile/errors | `unity_write_batch_register`, `unity_safe_compile_and_wait`, `unity_compile_errors` |
| Console | `unity_console_tail_logs`, `unity_console_search_logs` |
| Persistent Console | `unity_console_capture_*`; use `afterSequence` / `nextSequence` for live tails, and `fromSequence` / `toSequence` plus `continuationToken` for filtered large captures |
| Optional UPilot Tracer | `unity_monohook_tracing_status`, `unity_monohook_tracing_configure`, `unity_monohook_tracing_events`; load `upilot-tracer` and read its `references/monohook-tracing.md` before configuration |
| Configuration CSV | `unity_config_csv_get`, `unity_config_csv_patch` |
| Texture importer | `unity_texture_importer_get`, `unity_texture_importer_patch`, `unity_asset_reimport` |
| Hang diagnostics | `unity_hang_status`, `unity_hang_capture`, then `unity_hang_capture_status` for the original `captureId` |
| NavMesh diagnostics | `unity_navmesh_status`, `unity_navmesh_sample`, `unity_navmesh_triangulation_summary` |
| Runtime profiler | `unity_profiler_capture_start/status/stop`; read `upilot-diagnostics`'s `references/performance-capture.md` |
| Project technology and script dependencies | `unity_project_stack_detect`, `unity_script_analyze`, `unity_script_dependency_graph`; read `project-analysis.md` |
| Scenes/objects/components | `unity_scene_*`, `unity_gameobject_*`, `unity_component_*` |
| Bounded scene context | `unity_scene_summary`; inspect coverage before treating counts as totals |
| Persisted prefab fields | `unity_prefab_patch`; dry-run, inspection, confirmToken under standing authorization, persisted verification |
| Assets/prefabs/materials | `unity_asset_*`, `unity_prefab_*`, `unity_material_*`; use `unity_asset_dependencies` for reference audits |
| Prefab physics audit | `unity_prefab_physics_audit`; inspect findings and coverage through `project-analysis.md` before proposing edits |
| Shader diagnostics | `unity_shader_inspect`, `unity_shader_check_errors`; use `unity_shader_list` only for discovery |
| Packages | `unity_package_*` |
| Explicit UPilot stable Git upgrade | `unity_upilot_update`; retain its fixed `updateId` and query `unity_upilot_update_status` after reconnect; read `workflows.md` (UPilot Package Update) |
| Tests/builds | `unity_test_*` (retain `runGuid` across PlayMode reload), `unity_build_*`; read `native-tests-builds.md` for selection and result verification |
| Focused test union | `unity_test_list/run(testNames=[...], fixtures=[...])`; exact current selector fields only |
| Long package acceptance | `unity_upilot_acceptance_run` returns a Server-process Task immediately; retain `taskId`, then poll `unity_task_status`. Explicit `unity_task_start` with `retryCount=0` remains compatible. |
| Visual snapshots | `unity_camera_list`, `unity_snapshot_capture/status/collect_artifacts`; use `unity_snapshot_baseline_compare` for managed pixel/SSIM acceptance and `unity_snapshot_baseline_update` only through explicit two-phase approval |
| Choose a compiled Flow Step / inspect modes and schemas | `unity_automation_tests_catalog`; see `upilot-flow` built-in selection guide. Tool discovery lists MCP tools, not Step IDs. |
| Flow business tests | Load `upilot-flow`; use official validation/start with one complete `jobSpec.flowPlan` (schema v2), then observe the original run. Do not use retired `stepPlan`/`suitePlan` or a custom executor |
| Flow progress and executor diagnostics | `unity_flow_status`; read `upilot-flow`'s `references/flow-run-control.md` for batch/source/Case/Step counts and original identities |
| Authorized project-wide Flow reset | `unity_flow_reset`; inspect the current reset target and follow `upilot-flow`'s `references/flow-run-control.md`. This skips business cleanup and is distinct from service restart or artifact deletion |
| Long tasks | Dedicated test/acceptance/build/Capture/Snapshot tools and their status endpoints; Flow uses the dedicated workflow above. Generic callback orchestration and Task-wrapped Step launches are unsupported. Historical `unity_operation_status/wait/collect_artifacts` use original IDs, `detailLevel=summary` and bounded `maxTailChars`; RecoveryRequired is a blocker |
| Existing compiled API | `unity_reflection_call(typeName=..., methodName=...)` |
| One bounded reflection expression | `unity_reflection_call(expression=...)` |
| Bounded C# expression/statements | `csharp_eval`; open `execution_session` when state or handles must persist |
| Temporary CLR type/interface adapter | `reflection_emit_type` with a required `execution_session` |
| Trusted complete temporary C# source | `diagnostic_module`; read `diagnostic-modules.md` for explicit opt-in and module/session cleanup |
| Retained object inspection | `csharp_object_dump`; read `execution-tools.md` for user-code execution acknowledgement and limits |
| Asset copy/move | `unity_asset_copy`, `unity_asset_move`; read `editor-operations.md` for partial results, GUIDs and compilation |
| Known modal menu/Editor command | `unity_menu_execute` / `unity_editor_execute_command` with `expectedModal`; observe original `commandId` using `unity_operation_get` |
| Evidence locations and retention | Read `upilot-diagnostics`'s `references/evidence-retention.md`; completed reports, active resources and persistent state have different lifecycles |

`unity_reflection_call` resolves method versus expression mode from mutually exclusive arguments before execution. Never pass both shapes and never retry one engine through the other after a failure. There is no separate public expression alias. Expression mode remains one bounded expression, not a multi-step C# script.

Read `execution-tools.md` before using typed arguments, handles, sessions, `csharp_eval`, or `reflection_emit_type`.

Use mouse, keyboard, and drag tools only after verifying window, focus, layout, and target.
