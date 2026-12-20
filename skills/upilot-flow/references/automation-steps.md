# UPilot Flow authoring and execution

This is the stable authoring reference path. The framework is UPilot Flow: FlowStep,
FlowCase, FlowSuite, FlowPlan and FlowRun, in `CodingRiver.UPilot.Flow`.
Read this before authoring, changing, validating or running Flow tests. Read `flow.md`
for YAML, fixtures, optional providers and client selection. This never requires a sub-agent.

For writing examples and format-specific decisions, use [Step authoring](flow-step-authoring.md),
[Case design](flow-case-authoring.md), [Suite composition](flow-suite-authoring.md),
[JSON authoring](flow-json-authoring.md), [YAML authoring](flow-yaml-authoring.md) or
[C# authoring](flow-csharp-authoring.md) as needed. This reference retains the shared
execution contract; those guides explain how to author against it.

For native branching/loops, load [bounded control-flow authoring](flow-control-flow-authoring.md).
For execution/log/error policy or shared fixtures, load [policies and fixtures](flow-policies-fixtures.md).
Use [run control](flow-run-control.md) for current progress, original-run controls and explicit all-Flow reset,
and [CI and reports](flow-ci-reports.md) for automated submission and evidence export.

## Required workflow

Use Flow by default when no test approach is specified; preserve explicitly established
NUnit/Unity Test Framework/pytest tests and their native tools. They keep their own
unit-test and engine-test responsibilities. A sequence of tool calls alone is not a Flow test.
Business needs may justify a non-Flow approach with a brief reason, without an extra
framework-choice approval. Once a test uses Flow plans and lifecycle, wrapping or
renaming it does not exempt it from the execution contract below.

For new Flow case orchestration, prefer **JSON -> YAML -> C# plan construction**,
defaulting to `.flow.json`. Respect an explicit user format or established project
convention; retain existing cases unless migration is requested. This format order
does not restrict implementing a missing business Step in C#. Reuse the compiled
built-in/approved project catalog first; extend a public Flow base only for an
unsupported business action/assertion, then call its registered ID from JSON/YAML.
See `flow.md` (Case authoring policy) for source selection and naming.

1. Query `unity_automation_tests_catalog` and inspect [built-in selection](builtin-steps.md) and approved project cases. Reuse registered IDs.
2. Compose the complete FlowPlan v2, including Normal, Finally, data and fixed budgets.
3. Validate through `unity_operation_validate` or `FlowExecutionService.ValidateFlowJson`.
   Static validation creates no run, Capture, window, device or execution effects.
4. Start once using `unity_operation_start` or the applicable official C# client.
   Admission rechecks current permission, fresh authoritative Editor facts and the original slot.
5. Observe original operation/run identities and exact acceptance receipt until terminal.
   The sole `FlowStepExecutor` owns callbacks, control flow, cancellation, cleanup and reports.
6. Inspect business outcome, cleanup, evidence and report independently. Accepted is not passed.

New Operations accept only `jobSpec.flowPlan`. Presence of `stepPlan` or `suitePlan`,
including null, is `FLOW_LEGACY_PLAN_RETIRED`. Retired Step/Suite importers are
removed. Author a current FlowPlan or use the current YAML importer. Handwritten
start/status/cancel callbacks and Task-wrapped replacement launchers are unsupported.

Skills and Python clients compose, submit and observe; they never sequence callbacks,
maintain another business timeout/retry/Finally loop or fabricate reports. Do not invoke
Execute, Tick or Cleanup directly. Thin official clients and isolated framework unit fixtures
are allowed. A blocked MCP route cannot be bypassed through C#, reflection, eval or a menu.
If runtime admission is unavailable, report it; a genuine switch of test approach must
state the changed coverage and cannot count as Flow acceptance.
An older deployment's `GENERIC_ORCHESTRATION_DISABLED` is also a blocker, not
permission to reintroduce custom callbacks or a Task-wrapped launcher.

## Public entry points

All `FlowExecutionService` C# calls execute on the Unity main thread:

- `CatalogJson()` discovers registered Step IDs, metadata and diagnostics.
- `ValidateFlowJson(planJson)` returns static diagnostics, plan hash and hash format.
- `AdmissionFlowJson(planJson,expectedPlanHash,hashFormat)` observes fresh admission without reservation.
- `StartFlowJson(operationId,planJson,expectedPlanHash,hashFormat)` submits once.
- `FlowStateJson(runId,operationId)`, `CancelFlowJson(runId,operationId)` and
  `FlowArtifactsJson(runId,operationId)` refer to the original run.
- `CurrentCaseOccurrencesJson(runId,operationId)` reads already dispatched occurrences
  in the current Case; it neither initializes nor advances work. It does not predict IDs.
- `StatusFlowJson(batchId="",runId="",detailLevel="summary")` reads project Flow
  progress, controls and responsibility from the existing owner without initialization.

MCP callers use `unity_operation_status/wait/cancel/collect_artifacts` with the original
Operation. A lost response remains unknown; never resubmit Start to obtain another response.
The CLI is `python -m upilot_mcp.flow_ci --project <exact-project> --job <job.json> --output <dir>`.
A source file, package version or healthy Server does not prove these APIs are deployed.

`unity_flow_control` submits identity-bound Pause/Resume/SingleStep commands to an
existing run. A pending control receipt is not committed adoption; controls do not
renew budgets or change Unity mode. See the run-control guide before using them.
`unity_flow_status` observes current project Flow from all entry points;
`unity_flow_reset` explicitly resets all project Flow using the original status
target and skips business cleanup. Read the same guide for their distinct semantics.

## Register and implement a Step

Add a project Step only after confirming the required action/assertion is unavailable
from built-ins or existing approved Steps. For new JSON/object Steps, prefer
`FlowObjectStepBase` and the [object context contract](flow-object-context.md):
read `FlowStepContext.Arguments`, declare `Arguments` for parameter schema and override pure
`ValidateArguments` for cross-field business checks. Business effects belong in its
executor-committed callbacks, never in constructors, validation or plan construction.
`FlowJsonStepBase` remains supported for existing string callbacks; migration does
not change Case JSON/YAML binding syntax or the executor lifecycle.
Cases referencing this C# implementation still prefer JSON, then YAML. Select another
public base below when its lifecycle or recovery contract is required.

Inspect the installed package's `Editor/Flow/Contracts/IFlowStep.cs`,
`FlowStepAttribute.cs` and `Editor/Flow/Editor/Authoring/` before editing a project adapter.
Use `[FlowStep("project.stable_id")]` on each concrete, nongeneric class with a public
parameterless constructor. Attributes are not inherited. Constructors and Validate must
have no effects. `upilot.*` IDs belong to package built-ins. Do not write to a registry.

`IFlowStep` is the lifecycle contract. Native execution additionally requires the phased
protocol. Use `FlowReadOnlyStepBase` for a pure observation/assertion, or
`FlowPhasedStepBase` for actions. Do not simply rename an old `IAutomationStep` class
and perform its old mutation directly in Execute.

| Callback | Contract |
| --- | --- |
| Validate | Static syntax/schema only; empty runId; fresh validation instance |
| Execute | At most once per occurrence; parse/freeze targets and propose work |
| ExecuteCommittedPhase | Perform only the exact owner-committed operation and identity |
| PlanNextPhase | Optional `IFlowPhaseContinuationStep`; propose the next original phase, never dispatch it |
| Poll / GetError | Read original progress; no business mutation, checkpoint write or private input retry |
| Cancel / Cleanup | Bounded original owner callbacks; resource requests follow the native protocol |
| Restore | Observe original durable work only; never Execute again; unsupported is explicit |

Every lifecycle callback keeps arguments last. Base helpers include `Succeed`, `Fail`,
`Skip`, `ValidationOk`, `ValidationError`, `ResultJson`, `RestoreResultJson` and `IsRunning`.
Return Running while work is incomplete. Failed/Canceled results need a stable nonempty
error code. GetError adds detail without changing that machine code. Cleanup permits
Running/Succeeded/SucceededWithWarnings/Failed. TimedOut belongs to the executor.
Real exceptions/failures require visible red Console diagnostics with original stacks.

An ordinary read-only example (not an authorization to install or run):

```csharp
#if UNITY_EDITOR && UPILOT
using CodingRiver.UPilot.Flow;
using UnityEngine;
using UnityEngine.SceneManagement;
[System.Serializable] public sealed class ScenePathValue { public string value; }
[FlowStep("example.assert_active_scene", ArgumentsExample = "\"Assets/Scenes/Launch.unity\"")]
public sealed class AssertActiveScene : FlowReadOnlyStepBase, IFlowStepMetadataProvider
{
    public FlowStepMetadata DescribeMetadata() => new FlowStepMetadata {
        argumentEncoding = "json", argumentSchema = "{\"type\":\"string\"}",
        inputSchema = "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
        outputSchema = "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
        allowedModes = new[] { "edit", "play", "paused" }, requirements = new[] { "authoritativeEditor" },
        readOnly = true, recoverySupport = "unsupported"
    };
    public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        => string.IsNullOrEmpty(arguments)
            ? ValidationError("EXAMPLE_PATH_REQUIRED", "Expected the approved scene path.") : ValidationOk();
    public override void Execute(string runId, string instanceId, string contextJson, string arguments)
    {
        var scene = SceneManager.GetActiveScene();
        if (scene.IsValid() && scene.isLoaded && scene.path == JsonUtility.FromJson<ScenePathValue>("{\"value\":" + arguments + "}").value) Succeed();
        else Fail("EXAMPLE_SCENE_MISMATCH", "The approved scene is not active.");
    }
}
#endif
```

For mutations, Execute calls `ProposePhase(runId,instanceId,key,operation,...)`.
`ExecuteCommittedPhase` first calls `RequirePhase(phase,operation)` and uses the supplied
RunId, InstanceId, ContextJson, Arguments and ticket. Persist the original business value
in the writable committed callback before changing it. Continuations use the preceding
TicketId; a proposal receipt is not effect permission. Re-read current callback context,
keep local observation fields detached, and never let escaping async callbacks write.

No `.Wait()`, incomplete `.Result`, `GetAwaiter().GetResult()`, blocking process wait,
`async void`, independent Editor update scheduler or repeated input is allowed. Keep
Unity APIs on the main thread; ordinary IO workers return to the original owner.

## Context, arguments and outputs

Native JSON is `format: "upilot.flow"`, `schemaVersion: 2`. A FlowSuite selection contains
FlowCases; each has Normal and Finally control trees. Supported bounded control nodes
and binding rules are validated by Core, not by a custom Python/YAML interpreter.

```json
{
  "displayName": "Approved smoke",
  "consoleCapture": {"enabled": false},
  "flowPlan": {
    "format": "upilot.flow", "schemaVersion": 2, "name": "Approved smoke",
    "budget": {"totalMs": 180000},
    "caseDefinitions": [{"caseId": "smoke", "finallyTimeoutMs": 5000,
      "normal": {"kind": "Action", "nodeId": "wait", "stepId": "upilot.wait_seconds", "arguments": {"seconds": 0.1}, "timeoutMs": 1000, "cleanupTimeoutMs": 1000},
      "finally": {"kind": "Sequence", "nodeId": "finally", "children": []}}],
    "suite": [{"selectionId": "smoke-default", "caseId": "smoke", "inputs": {}}]
  }
}
```

Use the actual approved case and budgets, not this illustrative wait as acceptance.
Each Step must explicitly supply non-null metadata with `argumentEncoding=json`.
Arguments are JSON values checked against the declared schema; no string coercion is performed. Strict parsers reject duplicate fields,
unknown fields, malformed JSON and invalid/nonfinite values. Validate and execution use
the same grammar, with separate instances. Missing metadata is a registration/compile error.

Checkpoint/shared/input objects are detached snapshots. `SaveCheckpoint`,
`SaveSharedValue` and `PublishOutput` require the exact current occurrence, owner and
writable main-thread callback. Native writes join the owner's draft and persisted commit;
a helper return alone does not certify worker completion or permit an uncommitted effect.
Outputs become visible only after successful business execution and verified cleanup.
Failed producers cannot feed a Finally consumer. Semantic built-ins expose a typed string `valueJson` output and `expectedJson` / `valueJson` input for values whose JSON type depends on the condition or property. Bind these explicit encoded fields; raw polymorphic `value` / `expected` schemas cannot satisfy concrete native dataflow. The importer rewrites only known built-in semantic pairs, never arbitrary project metadata. Restoration uses original checkpoints,
not a successful-output assumption. Repeated node aliases require exact occurrence IDs;
do not concatenate run IDs or guess the latest alias. Source paths do not grant ownership.

## Resources and evidence

Use `ProposeResource` / `ProposeResourceOperation` and `ObserveResource`. A receipt is
not success: require terminal, verified observation of the original resource. Do not
reacquire on reload, use a substitute window/device or stop another owner's resources.

For project attachments, `FlowPhasedStepBase.ProposeTextArtifact` and
`ProposeJsonArtifact` propose exact UTF-8 content at a contained project path. JSON must
be one valid value. Observe the returned ResourceId until verified before reporting
success. Use immutable per-occurrence paths. The worker owns path validation, actual
bytes, size/hash, durable registration and final revalidation. Never write a file yourself
and fabricate an attachment receipt. Synchronous `WriteTextArtifact/WriteJsonArtifact`
are retired guards in v2 and throw `FLOW_V2_ARTIFACT_USE_RESOURCE_PROTOCOL`;
`RegisterArtifact` cannot adopt arbitrary unverified project files.

Keep Capture/Snapshot/Gizmos under the owner. Self-contained Cases may start their
Capture with `upilot.console_capture_start`; Operation `consoleCapture.enabled` must be
false. New Python Flow Operations do not start a second outer Capture. Historical
borrowed-Capture records retain read-only observation and their original stop rights.
A new run must not inherit unknown ownership, tokens or a previous run's Capture.

Capture uses a fixed final range with manifest/summary/raw segment identity and hashes.
Missing pages, dropped records, changed files, invalid policy or expired evidence budgets
are failures. Unmatched Console records (including Error/Exception/Assert) are diagnostic only; explicit denies and exceeded allow budgets still fail. Only explicitly
marked service-observation Warnings receive the existing observation-ignore treatment;
plain text matches and all business errors keep ordinary policy. Never hide failures to
make a plan pass. Preserve first errors and complete Console artifacts, including stacks.

Snapshot must use the accepted exact target and actual original request. Visible Skip
has no pixels. Do not synthesize textures or choose another window/full-display fallback.
Gizmos use exact owned windows; no extra listener, layout change or replay during reload.
Frozen Core reports, JUnit and hash-verified attachments are authoritative. Compatibility
exports derived offline are presentation only; a path or export file is not a test result.

## Admission, deadlines and termination

Admission requires fresh authoritative Editor state and an unoccupied executor. Reject
compilation, updating, unknown facts and mode transitions before effects. Valid paused,
PlayMode and custom plans remain possible; mode changes are explicit Steps. No implicit
EditMode switch, unpause, scene overwrite, package install or recovery retry.

Normal cleanup timeout abandons remaining Normal and enters Finally once. First hard
Finally failure/timeout freezes later business callbacks and explicitly skips remaining
Finally. Only already owned Capture/Snapshot/Gizmos release uses that item's original
cleanup budget; do not create a new budget, invoke skipped teardown or claim release
from a cleanup observation alone. Warnings, allowed Skip and normal cancellation keep
their declared semantics. New plans share technical cleanup with the original Finally deadline, then use the frozen
report budget for evidence/report IO (new project default 15 seconds). Legacy accepted
plans without the frozen field retain their original 60-second finalization window.
Restore never rereads project settings or grants a new deadline. Hard Finally freeze
does not wait another ordinary evidence window.

Preserve original IDs, acceptance receipts, fixed deadlines, service lifetime and worker
identities across reconnect and Domain Reload. Observe uncertain dispatched work; never
replay it. A real service restart invalidates old execution eligibility; histories are
read-only and never re-enter the active queue. Terminal outcomes do not reopen. Missing
or corrupt history/fences are explicit and must not be cleared to admit a new run.

## Verify changed authoring

Compile in the authorized project, inspect the exact catalog registration/metadata, then
use the narrowest authorized checks for arguments, no-effect validation, success/failure,
cancellation/timeout, original identity and actual cleanup. Async tests need a controlled
suspended production call, started signal and safe finally cleanup, not timing alone.
Use async Task or frame-yielding UnityTest; never NUnit synchronous async bridges.

When package integration is optional, guard the whole adapter with `UNITY_EDITOR && UPILOT`.
Do not leave runtime reverse dependencies or assume removal of a manually added define.
A macro scan is not proof of package-absent or Unity-version compilation. Report tested
project/version/macros and unexecuted coverage. Examples, prior version baselines and
successful compilation do not establish business acceptance.
