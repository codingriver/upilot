# Locate validation for an UPilot change

Paths below are repository-relative. This is a starting map, not a test manifest
or permission to run every listed layer. Read the changed implementation and its
callers, then select the existing fixture/methods that exercise that behavior.
Check the nearest `.asmdef`, package dependencies and live discovery before
claiming an assembly or provider is available.

| Changed surface | Current validation location and assembly |
| --- | --- |
| `Editor/Flow/Core`, Contracts, YAML and pure selectors | `Tests~/UPilot.Tests/Tests/Editor/Core/Flow/`, `UPilot.Flow.Core.Tests` (`noEngineReferences=true`) |
| `Editor/Lifecycle/Core` | Pure FSM fixtures under `Tests~/UPilot.Tests/Tests/Editor/Core/Flow/Lifecycle/`; Manager/Bridge effects under `Tests~/UPilot.Tests/Tests/Editor/Integration/`, `UPilot.Editor.Tests` |
| `Editor/Core` compile, UStatus, service adapters and settings | `Tests~/UPilot.Tests/Tests/Editor/Integration/`, `UPilot.Editor.Tests`; check related Python state/WriteBatch tests when the wire contract changes |
| Flow Integration, Runner, built-in Editor UI and result projection | `Tests~/UPilot.Tests/Tests/Editor/Integration/`, `UPilot.Editor.Tests`; existing `FlowManagementToolsTests` and `FlowRunnerProgressTests` cover their respective boundaries |
| Optional UITK/Input System providers and tracing | `Tests~/UPilot.Tests/Tests/Editor/Optional/`; dedicated `UPilot.Flow.UIToolkit.TestFramework.Editor.Tests`, `UPilot.Flow.InputSystem.TestFramework.Editor.Tests` and `UPilot.MonoHook.Tracing.Editor.Tests` preserve dependency isolation |
| Flow sample contracts | `Tests~/UPilot.Tests/Tests/Editor/SampleContracts/`, `UPilot.Flow.Tests`; InputSystem has its own child assembly. Availability depends on the actual SDK/version/provider constraints |
| Runtime UI adapters and frame behavior | `Tests~/UPilot.Tests/Tests/PlayMode/`, `UPilot.PlayMode.Tests`, `UPilot.RuntimeUI.PlayMode.Tests` and `UPilot.RuntimeUI.*.PlayMode.Tests`; use owned shared fixtures under `Tests~/UPilot.Tests/Tests/Fixtures/Runtime/` |
| Business acceptance across Editor/Runtime UI, compile/reload or reports | Native plans under `Tests~/UPilot.Tests/Tests/Flow/Cases/` and `Tests~/UPilot.Tests/Tests/Flow/Suites/`; supporting Steps under `Tests~/UPilot.Tests/Tests/Flow/Steps/Editor/`, including `UPilot.Acceptance.Flow.Steps` and feature-specific assemblies |
| Server facade, dispatch, process-local work and handshake storage | Select pytest cases under `upilotserver~/tests` using [upilot-server-development](../../upilot-server-development/SKILL.md). For wire changes also validate the affected Bridge behavior on the verified deployment. |
| AssetProbe and tracing | Shared Editor/AssetProbe, Editor/Optional/AssetProbe.* and Editor/Optional/MonoHook.Tracing fixtures, plus Python test_assetprobe*.py |
| Memory, layout, rendering and Frame Debugger | Shared Editor/MemoryExplorer, Editor/UGUILayout, Editor/RenderingDiagnostics and test_editor_plugins.py |
| Runtime setup, restart, upgrade and queue | Shared Editor/Integration plus test_package_update.py, test_source_runtime_contract.py, test_restart_modes.py and test_queue_bulk.py |
| Darwin worker and standalone installer | test_darwin_process.py, test_managed_stop.py and [Mac host tests](../../../../Tests~/MacDistribution.Tests~/README.md) |

The canonical project's installed test package and `testables` declarations are in
`Tests~/UPilotTest/Packages/manifest.json`. The shared layout and temporary-resource
rules are documented in [the test package README](../../../../Tests~/UPilot.Tests/README.md).
Its historical counts and acceptance records are not current discovery evidence.

## Unity and Server state

Unity adapters below are in `Editor/Core/`, Python modules in `upilotserver~/src/upilot_mcp/`, and pytest files in `upilotserver~/tests/`.

- **Bridge readiness.** In `server.py`, `WsOrchestratorServer._complete_bootstrap` commits the matching snapshot,
  sends `session.bootstrap.ack`, then calls `BridgeConnectionController.acknowledge` in `connection/controller.py`. In Unity,
  `UPilotBridge.Readiness.cs` verifies the ACK and passes it to `UPilotMcpServerManager.TryCommitBridgeReady`.
  Select `ServiceLifecycleMachineTests.BootstrapSuccess_RequiresCurrentConnectionAndVerifiedReceipt` for the Unity FSM,
  `UPilotBridgeReadinessTests.ExactAckCommitsManagerReadyOnceAndRetainsSnapshotIdentity` for ACK handling, or
  `test_bridge_frame_boundaries.py::test_session_order_survives_reconnect_and_resets_only_after_new_bootstrap` for session ordering over WebSocket.
- **Editor state and compile results.** `UStatusService.Persist` publishes `.upilot/temp/EditorExecutionState.json`
  through `UStatusSnapshotFile.Publish`. `PersistToDisk` in `UPilotCompileService.Evidence.cs` writes and reads back
  `.upilot/temp/state/CompileErrors.json`. Compile milestones and startup observations both use
  `UStatusSnapshotFile.Publish` for atomic replacement. Readers share deletion on Windows so
  an open reader can finish reading its snapshot during publication. The Bridge sends ordered snapshots to `StateStore.update_editor_execution_state` in `state_store.py`.
  For concurrent snapshot readers select `UStatusServiceTests.ReadersObserveCompleteRevisionsAcrossOverwrite`.
  For failed compile readback select `UStatusCompileOwnerTests.FailedTaskReadbackDoesNotPolluteUnityState`.
  For Server-side correlation select `test_editor_execution_state_v2.py::test_only_correlated_terminal_snapshot_verifies_pending_batch`.
- **WriteBatch lifetime.** The automatic compile path in `domain/resource_service.py` freezes the round in
  `StateStore.freeze_write_batch_round` before dispatch. Select `test_write_batch_rounds.py` for membership and the
  original Unity compile owner, or `test_current_state_schema.py::test_reload_retains_deferred_work_but_new_server_has_no_dispatch_authority`
  for the original deadline across reconnect and the empty queue in a new Server.
- **Project file locations.** Follow each path to its writer. `UPilotOutputPaths.ServerDatabase` still names the old SQLite file.
  `StateStore.configure_project` ignores that database and the old `recovery.jsonl`. The Server keeps task progress in memory,
  logs requests for diagnosis and commits `.upilot/temp/server/bootstrap.json` through `bootstrap_receipt.py` at handshake.
  Select `UPilotOutputPathsTests.StateLayoutAdoptsOneStoreAndPreservesConflicts`
  for Unity state migration or `test_current_state_schema.py::test_old_stores_are_never_opened_or_modified` for legacy Server files.
  See the [Unity path definitions](../../../../Editor/Outputs/UPilotOutputPaths.cs) and [Server path definitions](../../../../upilotserver~/src/upilot_mcp/output_paths.py).

## Reuse existing selection and observation tools

- Native Unity tests: use `unity_test_list` with exact selectors, inspect matches,
  then use the official native/acceptance tool. Preserve its original task/run
  identities through terminal results and cleanup. Follow the repository
  [acceptance procedure](acceptance.md#native-package-acceptance).
- For changes to Flow sources, references or Runner discovery, follow the
  [source and Runner checks](flow-acceptance.md) before reporting catalog coverage.
- Flow execution: use the registered catalog, complete plan validation and the
  official Flow start/observation path. The shared Runner source root is
  `Packages/io.github.codingriver.upilot.tests/Tests/Flow`. Do not wrap business
  Flow callbacks in NUnit or pytest as a substitute executor.
- Python: select the affected pytest file or node IDs using the existing Server
  environment. A Python pass does not establish Unity compilation or live Server
  deployment. For fixed CI selections, defaults and artifact interpretation, use
  [CI checks and evidence](../../upilot-development/references/ci-evidence.md).
- Exact repository HTTP calls: reuse `upilotserver~/scripts/p0_acceptance_call.py`
  when the intended registered endpoint is not injected. Its project checks and
  immutable observations remain part of the procedure; do not hand-roll transport.
- Inventory or requested smoke runs: inspect `upilotserver~/scripts/flow_test_inventory.py`,
  `upilotserver~/scripts/flow_test_acceptance.py`, `upilotserver~/scripts/run_smoke_tests.py` and `Tests~/SmokeTests.json` before
  selecting them. The smoke runner defaults to all layers, so it is not the default
  validation command for an ordinary source edit. Resume observes an original
  receipt; it does not authorize another start.

For documentation or Skill-only edits, choose the [checks for the authoritative source](../../upilot-development/references/template-maintenance.md#select-the-authoritative-source).
Preserve optional-package dependencies and defines. Report missing discovery for the requested selection without installing an SDK or broadening the run.

## Lifecycle refactor acceptance

Keep one lifecycle writer per endpoint. Exercise the pure Unity FSM with a fake monotonic clock, then validate the real Manager and transport through canonical correlated WriteBatches and targeted EditMode tests. Verify preparation/storage failures, once-only OS effects, expired candidates and delayed callbacks. Querying health/status must not change state or timeout behavior.

Verify the process identity and bootstrap receipts on the actual deployment. Check that a service restart invalidates prior activity before subscriber cleanup. Keep the original maintenance ID separate from any interrupted acceptance Task. To follow that Task, use the [connection-loss procedure](acceptance.md#observe-work-after-a-connection-loss).
