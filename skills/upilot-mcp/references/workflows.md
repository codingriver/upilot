# Workflows

## Connection And Editor Readiness

Use [common.md](common.md) for exact project identity, capability discovery and
ordinary Editor readiness. Read-only diagnosis may use incomplete evidence, but
must report it as incomplete. Authorized maintenance uses the admission rules in
[safety.md](safety.md); it is not an ordinary Editor mutation.

## Deployment Freshness

Use this preflight after Server/Bridge/protocol changes or for suspected version mismatch.
It is not a new gate for every ordinary Editor operation.

1. For each intended endpoint, record its exact project path and expected package/Server
   deployment source. Query `unity_mcp_status`; retain Server PID separately from Unity
   PID, Bridge session/identity-contract version, producer epoch and session-scoped snapshot sequence.
   A new Bridge session is not proof of Domain Reload; require separate compile/reload evidence.
2. Record the Server process start time and loaded build/source identity only when
   available from evidence tied to that exact process. Current
   `runtimeIdentity.mcpServer` supplies a PID, not loaded-source attestation. Unity's
   `processCreatedAt`, package acceptance `sourceIdentity` and the files currently on
   disk are not substitutes for Server identity. For an EXE, compare its selected build,
   not unrelated Python checkout timestamps.
3. Classify the evidence as **verified**, **suspected-stale**, or **unverified**. A Server
   predating relevant source edits is a risk indicator, not conclusive proof. `/health`
   reachability, equal version strings, matching disk hashes or a later process start
   alone cannot establish that the intended code was loaded. Missing evidence must remain
   unverified; do not mislabel this as a network fault or report deployment acceptance.
4. If refresh is necessary, follow `safety.md`'s Controlled Deployment Refresh procedure.
   Unknown freshness never triggers an automatic restart. Preserve active task/run/operation
   identities; report a busy or unobservable endpoint instead of disrupting its work unless
   an explicit restart request authorizes `unity_service_restart` for that project.
   That route aborts in-flight UPilot work without replaying it.
5. After an authorized refresh, recheck the exact project, connection, relevant identities
   and one real read-only call. Report the evidence actually established; reconnect success
   alone is not source attestation. Retain previous identities only as history after a service restart; never replay start.

This workflow does not introduce a runtime fingerprint API. Actual service restart resets both
Server and Bridge activity, even when only one component changed.

## Compile Fix

Read `upilot-mcp`'s `references/editor-operations.md` (Writes And Validation) before
editing C# or assembly inputs. That is the write-batch and compile procedure:
inspect matching errors, save the intended batch, register once, and observe its
original verified terminal evidence. Do not start another compile to replace a
missing observation. For a suspected hang or deployment mismatch, use
`upilot-diagnostics` before another dispatch.

## Scene Or Asset Change

1. Read/find the exact target.
2. Use the matching semantic tool.
3. Save only when persistence is required.
4. Verify by reading the changed object or asset again.

## Tests And Builds

For native NUnit/Unity tests, package acceptance or standalone builds, read
`upilot-mcp`'s `references/native-tests-builds.md`. Use their dedicated tools and
retain the original run/task identity through terminal results and cleanup.

Default unspecified business tests to Flow while preserving an established approach.
Before Flow authoring or execution, load `upilot-flow` and its
`references/automation-steps.md`; select additional authoring/control guides there.
The official executor owns Step lifecycle. Do not substitute individual callbacks,
a Task wrapper or another runner when Flow admission is blocked. Genuine non-Step
tests retain their own tools and must not be reported as Flow acceptance.

## UPilot Package Update

Use the dedicated update tools when a UPilot upgrade is needed for the current task,
without another user authorization step. Establish the need before changing the package;
unknown freshness alone is insufficient. First call
`unity_mcp_status`, require `connected=true/serverReady=true`, and retain the exact
project path, Server process ID and Bridge session ID. The project must already be
configured, use an official HTTPS Git stable tag with the matching Python Server, and have effective
project write permission. Stable EditMode and an idle
execution/compile/Capture inventory are required; report busy work without canceling it.

1. Generate one UUID `updateId` and call
   `unity_upilot_update(updateId, expectedProjectPath, expectedServerProcessId, expectedBridgeSessionId, version="")`.
   An explicit `version` accepts `MAJOR.MINOR.PATCH` with an optional `v` prefix.
   Omission selects latest stable once and freezes that target. Downgrades,
   prereleases, arbitrary URLs, local checkouts and first installation are unsupported.
   Migrate legacy EXE installations through UPM with the original configuration backed up.
2. Retain the returned update operation ID, target and original deadline. The Editor
   checks the exact release, dependency lock size and SHA-256, prepares the required
   Python environment before stopping the old service, then uses
   UPM for package replacement and Manager for stop/start. The target release must
   advertise `upilotUpdateProtocolVersion=2`. Journal `schemaVersion=1` is separate.
   A v1 terminal record is history only. Active v1 updates cannot resume on v2. A same-version request is a no-op only when package identity and the
   matching service are already verified; ordinary faults use the repair entry.
3. Expect MCP to disconnect during Server replacement or script reload. Reconnect to
   the same project and call `unity_upilot_update_status(updateId, expectedProjectPath)`.
   The status tool is read-only and can read the Editor-persisted record after Server
   replacement. A missing record or an unverified process leaves the outcome unknown.
   Do not renew the deadline, infer failure solely from a disconnected
   response, or issue a fresh update. Repeating the original ID and arguments returns
   its record; conflicting arguments or another active update are rejected.
4. Completion requires the exact target package/version/commit and the matching
   Manager Ready result, authenticated connection and bootstrap receipt. Preserve
   stop/start IDs and the failed phase for a failure or unknown receipt. Download,
   UPM acceptance, a new PID and HTTP health are not completion evidence.

The user can cancel through **取消更新并解除保护** or stop the service in the panel.
Cancellation prevents undispatched work; an already submitted UPM replacement or
Manager operation may still finish. Late callbacks cannot reactivate the canceled
task. There is no automatic rollback, restart retry or cross-Unity-process resume.
If MCP is unavailable, retain the original ID and use the panel rather than shell or
reflection to restart the service. This explicit update intent does not change the
ordinary authentication-failure/`Faulted` policy.

## Observe By Original Identity

| Identity retained at dispatch | Observe using | Never substitute |
|---|---|---|
| `writeBatchId` | `unity_write_batch_status(writeBatchId)` for the original batch in this Server process and its correlated Unity compile evidence | Latest execution snapshot or a new compile |
| Compile `compileRequestId` | `unity_compile_status(compileRequestId)` / `unity_compile_errors(compileRequestId)` | Passing a compile `operationId` to generic operation tools or triggering another compile |
| Generic `operationId` | `unity_operation_status` / `unity_operation_wait` | Another operation start |
| Long reflection `operationId` | `unity_reflection_operation_status` / `unity_reflection_operation_wait` | Generic operation tools, another reflection call or treating wait-window expiry as cancellation |
| Modal command `commandId` | `unity_operation_get(commandId=...)` | Repeating the menu/Editor command while its modal outcome is unknown |
| Hang dump `captureId` | `unity_hang_capture_status(captureId=...)` | A second capture because the first wait window elapsed |
| `taskId` | `unity_task_status(taskId)` (`detailLevel=full` for full report) | Another acceptance or test start |
| `runGuid` | `unity_test_results(runGuid=...)` | A test run without that GUID |

A Server restart drops its Task, generic Operation, WriteBatch and Hang Capture IDs. Ordinary Bridge reconnects and Domain Reload preserve those IDs and original deadlines. After restart, use a retained Unity run or Capture session ID, a report path or the dated logs. A missing Server ID leaves side effects and cleanup unverified.

Compile `operationId` is correlation metadata, not a generic job ID. If only that ID is known, retain it and query the original batch for linked evidence; do not pass it as `compileRequestId` or invent a request ID. `unity_compile_wait` observes idle state, not acceptance of a particular batch.

For reflection and modal details read `execution-tools.md` and `editor-operations.md`
in `upilot-mcp`; Hang capture observation is in `upilot-diagnostics`'s
`references/diagnostics.md`. An identifier's spelling does not make it interchangeable
with another tool family's identity.

The public acceptance call queues a Task in the current Server process; its immediate `ok=true` only confirms
receipt. Default Operation and acceptance Task `summary` objects are capped at 16 KiB
UTF-8 (excluding MCP framing); `summaryVersion`, `responseBytes`, collection totals,
and `truncatedFields` describe omissions. Request `detailLevel=full` for the persisted
report or collected evidence. `includeRawState=true` with `summary` omits raw state.

`unity_queue_cleanup()` is a read-only inventory, not authorization to restart or
clean anything. It covers current Server work, the Unity Flow checkpoint, a bounded Bridge queue
snapshot, Capture observation and OS Editor identity; inspect each source's result,
age, `complete` and truncation. A Bridge history list, ended known tasks, or zero
Capture sessions cannot prove the whole queue idle. Unknown, stale, disconnected,
truncated and Reload-affected sources remain `incomplete` even when listed items are
empty. For cleanup use the existing independent grant and exact-target preview flow.
For ordinary deployment refresh, retain each source's age, completeness and truncation; an incomplete inventory cannot establish an idle maintenance window. This does not remove the independently approved `unity_service_restart` exception in `safety.md`; that grant may interrupt in-flight work without proving the queue idle. An inventory alone never grants either cleanup or restart.

Public C# Capture owners can call `UPilotConsoleCaptureApi.VerifyStoppedAsync(sessionId)`:
`ok` means observation completed; only `stopped && artifactsVerified` establishes
this observation's cleanup evidence. It never stops a Capture, and a missing file is
not repaired. For `BRIDGE_RESPONSE_TOO_LARGE`, keep the original command or operation
identity and observe its state; `outcome=unknown` is not permission to replay a
business start. An oversize event or connection close 1009 marks its source incomplete.

### Bounded Acceptance Evidence Projection

Select known fields before serializing; `ConvertTo-Json -Depth` limits nesting, not
collection length, string length or UTF-8 bytes. The following is a task-local
read-only example over an existing response or artifact, not a new API.
Do not print raw state, whole errors or arbitrary nested objects.

Choose the input shape explicitly (do not guess it from missing fields):
- Task **summary**: pass `unity_task_status(..., detailLevel="summary")` response `.data`
  with `Kind=TaskSummary`. Counts are `.tests`; acceptance/compile/artifact are
  `.result.result`. A full Task is different: its `.acceptanceReport` uses `Kind=AcceptanceReport`.
- Full acceptance report / local `summary.json`: pass the report object with
  `Kind=AcceptanceReport`; counts and compile evidence are `.steps.testStatus.data`
  and `.steps.compile.data`. A saved report has no self-referential artifact hash;
  compute its actual file metadata separately and supply `Evidence`.
- The existing HTTP client's immutable observation file wraps the tool envelope in
  `.result`: for a task-summary observation pass `.result.data`, not the outer
  observation. Missing/unknown shapes are a coverage gap, not zero tests or success.

<!-- bounded-acceptance-projection -->
```powershell
function ConvertTo-UPilotEvidenceSummary {
    param($InputObject, [ValidateSet('TaskSummary','AcceptanceReport')]$Kind, $Evidence = $null)
    $omitted = [Collections.Generic.List[string]]::new()
    function Scalar($value, [string]$field) {
        if ($null -eq $value) { return $null }
        if ($value -is [string]) {
            if ($value.Length -gt 512) { $omitted.Add($field); return $value.Substring(0,512) }
            return $value
        }
        if ($value -is [bool] -or $value -is [ValueType]) { return $value }
        $omitted.Add($field); return $null
    }
    $report = $InputObject
    $tests = $InputObject.steps.testStatus.data
    $compile = $InputObject.steps.compile.data
    $errors = @($InputObject.steps.compileErrors.data.errors | Where-Object { $null -ne $_ })
    if ($Kind -eq 'TaskSummary') {
        $report = $InputObject.result.result
        $tests = $InputObject.tests
        $compile = $report.compile
        $errors = @($InputObject.error | Where-Object { $null -ne $_ })
    }
    $artifact = $report.artifact
    if ($null -ne $Evidence) { $artifact = $Evidence }
    $view = [ordered]@{ kind=$Kind }
    foreach ($key in @('taskId','runGuid','status','phase')) {
        $view[$key] = Scalar $InputObject.$key $key
    }
    foreach ($key in @('acceptancePassed','cleanupVerified','testIdentityVerified','sourceUnchanged','failureCode','failureMessage')) {
        $view[$key] = Scalar $report.$key $key
    }
    $view.tests = [ordered]@{}
    foreach ($key in @('total','passed','failed','skipped','cleanupSucceeded','resultAuthoritative')) {
        $view.tests[$key] = Scalar $tests.$key "tests.$key"
    }
    $view.compile = [ordered]@{}
    foreach ($key in @('writeBatchId','compileRequestId','compileOperationId','errorsVerified')) {
        $view.compile[$key] = Scalar $compile.$key "compile.$key"
    }
    $view.artifact = [ordered]@{}
    foreach ($key in @('path','bytes','sha256')) { $view.artifact[$key] = Scalar $artifact.$key "artifact.$key" }
    $view.errorTotal = $errors.Count
    $view.errors = @($errors | Select-Object -First 8 | ForEach-Object {
        [ordered]@{ code=(Scalar $_.code 'errors.code'); message=(Scalar $_.message 'errors.message') }
    })
    if ($errors.Count -gt 8) { $omitted.Add('errors[8:]') }
    # Mark upstream summary omissions separately; local projection cannot restore them.
    $view.upstreamTruncatedFields = @($InputObject.truncatedFields | Select-Object -First 8 | ForEach-Object { Scalar $_ 'upstreamTruncatedFields' })
    if (@($InputObject.truncatedFields).Count -gt 8) { $omitted.Add('upstreamTruncatedFields[8:]') }
    $uniqueOmissions = @($omitted | Select-Object -Unique)
    $view.projectionOmissionCount = $uniqueOmissions.Count
    $view.projectionOmissions = @($uniqueOmissions | Select-Object -First 8)
    $json = $view | ConvertTo-Json -Depth 6 -Compress
    if ([Text.Encoding]::UTF8.GetByteCount($json) -gt 16384) {
        # Even JSON escaping can exceed the limit. Omit, never cut invalid JSON or fake success.
        $json = '{"projectionOmitted":true,"reason":"16 KiB UTF-8 budget exceeded; inspect original evidence","acceptancePassed":null}'
    }
    return $json
}
```
<!-- /bounded-acceptance-projection -->

Example for an already-existing acceptance artifact (no test/compile is started):

```powershell
$report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
$evidence = @{ path=$reportPath; bytes=(Get-Item -LiteralPath $reportPath).Length;
    sha256=(Get-FileHash -LiteralPath $reportPath -Algorithm SHA256).Hash }
ConvertTo-UPilotEvidenceSummary -InputObject $report -Kind AcceptanceReport -Evidence $evidence
```

The example exposes at most eight error entries and 512 characters per scalar string,
then enforces 16 KiB UTF-8 overall. `errorTotal` counts only errors present in this
input; it is not the complete run's error count. Missing test/outcome/cleanup fields
remain null (unknown); task `status` or protocol `ok` does not establish acceptance.
Projection omissions require consulting the original evidence, not replaying a run.
Retain original artifact path/bytes/SHA256 separately if the projection is omitted;
read any additional error details in bounded pages rather than dumping the report.

## Multiple Projects

The configured project remains the default. Use an alternate only when existing project business rules explicitly authorize it and the current task explicitly selects it. Establish its full absolute path and dedicated HTTP endpoint before connecting; verify `paths.unityProjectAbsolute` against that exact target before any target tool call. Stop on a mismatch or unknown identity; never infer authorization from a matching basename or automatically switch projects. Do not broaden the existing exact-path acceptance allowlist.

Prefer that project's native registered tools. When an authorized second endpoint is not
injected, use the existing Streamable HTTP clients rather than hand-writing JSON-RPC/SSE.
Read the `upilot-setup` Skill's `references/client-configs.md` for the read-only `upilot_mcp.client_probe` handshake. A probe's
success is not proof that tools are injected into another AI client or that deployment is fresh.

- Keep `not_sent`, `sent_unknown` and `response_received` distinct. Connection/argument
  failures do not send the requested tool; a timeout after dispatch leaves execution
  uncertain. Never automatically replay a write. Poll established task/run/operation IDs
  through their normal status tools after reconnecting.
- Interpret protocol `ok` separately from the business outcome and cleanup fields.
  Record bounded evidence and immutable artifact path/bytes/SHA256; process identity
  summaries alone leave deployment freshness unverified.
- Keep credentials and ownership tokens out of command-line arguments, ordinary logs
  and reports. Use a client with secure owner-token lifecycle handling for Capture
  workflows; a read-only probe does not adopt or stop an existing Capture.
- Use task-local read-only probes for this routing validation; do not start a full test
  suite merely to check a second endpoint.

## Service observations

Observe the original operation and its controller-owned outcome. For an ordinary
restart, completion requires the exact authorized process/entry/port identity, old
process exit and released ports, authenticated matching new connection, and verified
`session.ready → session.bootstrap → session.bootstrap.ack` receipt. A new PID,
open port or successful Health request alone is insufficient; do not replay stop/start
to refresh evidence.

When compilation/import/reload interrupts a connection-only Attach/Reconnect with
no pending effects, the controller may end it as `Superseded` and retain one linked
successor intent in `WaitingForEditor`. The old request remains terminal with its
original deadline; observe the controller-admitted successor only after fresh stable
Editor facts and settled old preparation. Do not create another request yourself.
Expired, authentication, project or version failures are not revived. Explicit
Stop/Disconnect clears pending reconnect intent. Compilation while Ready preserves
the WebSocket connection; actual Domain Reload requires a new session/Hello/bootstrap.
Start/Restart/Repair/Update and unknown dispatched effects retain their original
owner, deadline and receipts while waiting. These are observation boundaries; FSM
implementation belongs to the UPilot repository's development rules.

Health success and failure are independent diagnostics. The single project observer
defaults to 20 seconds after the previous completion (range 1–600); existing saved
values remain unchanged. Windows read existing snapshots and never start another check.
Health warnings, including HTTP errors, timeout, malformed JSON and observed identity
differences, are visible in Unity Console despite logging toggles. They never change
authoritative failure/readiness state or authorize recovery. Version/channel/default
entry/module and cached pump/heartbeat/queue observations likewise do not block an
ordinary restart. Actual authorized entry, process identity, authentication and protocol
checks remain required. Explicit upgrades still verify their requested target version.

## Project Bridge Status Contract

- Project bridge status JSON should use generic fields where possible: `ok`, `operationId`, `status`, `phase`, `error`, `detail`, `elapsedSec`, `phaseElapsedSec`, `progress`, `failureSignature`, `artifacts`, `metrics`, and `domain`.
- UPilot parses only generic fields. Business fields belong in `domain` and are passed through unchanged.
