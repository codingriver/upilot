# Observe and control Flow

Read [the common contract](common.md), then the section for the intended query or
action. Progress inspection and control of an existing run do not require the
authoring guides. New or changed plans use [the execution contract](automation-steps.md).

Use `unity_flow_status` for a read-only current-project observation. Normal cancel,
all-Flow reset, queue soft stop, service restart and Unity restart have different
scope and cleanup semantics; use the operation table in `upilot-diagnostics`'s
`references/diagnostics.md` before choosing a stop action. Using UPilot supplies
standing action authorization; an explicit read-only restriction still excludes
these actions, and permission alone is not a reason to stop work.

Flow scheduling commands do not pause, resume or step Unity's PlayMode or advance
one Unity frame. Keep the mode required by the accepted plan; mode changes remain
explicit authorized Steps.

## Choose the intended command

Discover `unity_flow_control` and its current schema on the confirmed project.
The command applies to the original accepted Operation and Suite run:

| Command | Owner behavior |
| --- | --- |
| `Pause` | Stops new business Action admission at a safe boundary. An active Action and its owned cleanup continue; the snapshot can first show `PauseRequested`. |
| `Resume` | Returns scheduling to `Running` under the original plan and deadlines. It does not replay completed Actions or erase a failure. |
| `SingleStep` | Grants one Action occurrence at a safe boundary, then returns to `Paused` after that occurrence completes. |

An Action occurrence may belong to Normal, Finally or a loop Probe. Sequence/If
nodes and predicate evaluation are control transitions, not separate single-step
grants. A grant is not one Case, one source-code line or one Editor frame. If no
Action remains before a Case boundary, the owner can stop there without spending
the grant on a fabricated Action.

`SingleStep` requires no active unfinished Action and no unconsumed single-step
grant. To inspect a running plan, request Pause, observe a committed `Paused`
boundary, then request SingleStep. Do not issue several grants together or assume
that requesting Pause immediately interrupts a business callback.

Pausing never extends the original Case/Suite budget. Cancellation, deadlines and
safety cleanup retain their authority while scheduling is paused. A plan that has
already become terminal, lost its service eligibility or failed safety checks
cannot be reopened with Resume. See [execution policies](flow-policies-fixtures.md)
for the distinct failure-debug pause policy and its bounded timeout behavior.

## Bind commands to the original receipt

Keep the exact `operationId` and `runId` from that run's acceptance receipt. Each
new intended command needs a unique, nonblank `commandId`, at most 128 characters.
The current owner retains at most 256 committed control command records, including
owner-generated policy commands. Use a UUID for a new command and retain it with
the request/response; do not generate identities from a node alias or a newest-run
lookup.

For example, the argument object for a Pause request is:

```json
{
  "operationId": "<original-operationId>",
  "runId": "<original-suite-runId>",
  "commandId": "cb584b5f8a1c42bda80705e08db6bd37",
  "command": "Pause"
}
```

Replace the two receipt placeholders and generate the actual command ID before
calling the discovered tool. After a verified pause, use the same original run
identities with a new command ID and `command: "SingleStep"`, or `"Resume"`.
These examples describe commands for an authorized existing run; loading the Skill
does not start a run or authorize an unsolicited control change.

A committed repeated ID with the same kind is recognized by the Core. Reusing it
with a different kind is `FLOW_V2_COMMAND_ID_CONFLICT`. This duplicate protection
does not make the public tool a read-only query or authorize automatic retries.
A lost response remains uncertain: retain the request identity and observe the
original owner before deciding another action. Never replace an uncertain
SingleStep with a new command ID or Start another run to recover a response.

## Observe adoption and completion separately

The tool returns a control result inside its ordinary tool envelope. Inspect both
the envelope failure and the returned fields:

| Field | Meaning |
| --- | --- |
| `pendingCommit` | The command has been queued for persistence; the returned snapshot can still describe the preceding committed state. |
| `commandId` | The submitted control receipt identity. Its presence alone is not durable adoption. |
| `mode` | Committed `Running`, `PauseRequested`, `Paused` or `SingleStep`. |
| `commandIds`, `lastCommandId`, `lastCommandKind` | Retained committed commands and the latest adopted command. |
| `commitId`, `revision` | Original owner's committed snapshot identity/version. |
| `grantId`, `grantedOccurrenceId` | Original single-step permit and the exact Action occurrence it admitted, when present. |
| `deadlineUtcMs` | Original Suite deadline; controls do not renew it. |
| `pausedAtUtcMs`, `pauseDeadlineUtcMs`, `pauseTimeoutPolicy` | Failure-policy pause observations when applicable; zero/empty values are not an unlimited new pause budget. |
| `terminal` | The original Suite is terminal. It does not mean that it passed. |

For read-only observation, C# integrations can call
`FlowExecutionService.FlowControlStateJson(runId, operationId)` on Unity's main
thread. Flow Runner uses this same owner snapshot. Its parameter order differs
from the public MCP tool's named arguments: use names deliberately.

Use `unity_flow_status(runId="<original-suite-runId>")` for read-only MCP
observation. When `controlAvailable=true`, `controlMode`, `controlRevision`,
`controlCommitId`, `lastCommandId`, `lastCommandKind` and `grantedOccurrenceId`
describe the same committed owner. A changed latest command alone cannot prove
an earlier command was adopted; retain the original control receipt. Do not send
Resume as a query. Operation status/wait still observe overall progress, but an
executing Operation alone does not prove Pause or a single-step grant was adopted.

After a grant is observed, inspect the original occurrence's business result,
cleanup and evidence. `Paused` is a scheduling fact, not a passing assertion.
Use `unity_operation_status/wait/collect_artifacts` for the original Operation;
see [CI and reports](flow-ci-reports.md) for outcome and artifact interpretation.

## Query project Flow progress

Discover `unity_flow_status` on the confirmed project. It observes the existing
Flow owner used by Runner, MCP and C#; it does not initialize, restore, advance or
reset execution. Default `detailLevel="summary"` includes the current Batch,
source item, Suite, Case and actual Step occurrence, original identities/deadlines,
progress, controls and responsibility. `detailLevel="full"` also includes source
items, current Suite Case rows and all retained responsibility faults. It omits
authored plans, arguments and report bodies.

- Optional `batchId` and `runId` must match the retained current snapshot. `runId`
  accepts the Suite or current retained Case run ID. Mismatch is an error; this is
  not a historical search. Keep `unity_operation_status/wait/collect_artifacts`
  for a Server Operation's terminal result and artifacts.
- Check `initialized`, `error`, `busy`, `requestPending`, `hasResettableWork` and
  each object's `present`/`active`/`terminal`; an empty queue does not prove an
  available executor. A retained terminal Suite/Case is not an active run.
- `batchProgress` counts source items; `caseProgress` counts Case instances in
  the current Suite. `finished` includes failures, skips and cancellations; it
  is not `succeeded`. `warnings` is a subset of `succeeded`.
- `currentStep.ordinal` is one-based over generated occurrences including
  Finally. `instanceId` identifies that occurrence; `stepId` identifies the
  registered Step. A loop can execute one Step definition multiple times.
- Use `stepProgress.total` only if `totalKnown=true`. Conditional/loop plans have
  an unknown final denominator while active. `generated` and `finished` remain
  meaningful. Check `available` before interpreting Step counts.
- Responsibility `executionBlocked` and `blockingReason` describe infrastructure
  faults. Summary includes the blocking fault; use full for other faults.
  `isolatedWorkPending` counts observed isolated work, not live business Tasks;
  its presence alone is not a reason to reset or restart.

## Reset all project Flow under standing authorization

`unity_flow_reset` is the MCP equivalent of Runner's force-stop/reset-executor
action. Using UPilot constitutes full standing action authorization for the current
project and task, including necessary project-wide Flow resets. Do not request an
initial explicit grant, a separate reset/cleanup waiver, repeated approval or exact
tool-name wording. Automatically use the relevant Skills and tools as needed until
the user restricts or revokes that authorization.

Standing reset authorization includes all current-project Flow work, including other
chats' runs, and skipping business Finally/Cleanup. Inspect affected work and report
these effects without waiting for human confirmation. If the user requires business
cleanup, honor that constraint and use normal cancellation instead. Explicit read-only,
no-reset or one-time-only limits override the standing default.

| Current task and restrictions | Decision |
| --- | --- |
| The user uses UPilot for the current project and a Flow reset is needed for the task | Verify the current target and affected work, preserve failure/resource evidence, then reset without requesting permission. |
| Testing or diagnosis reveals residual Flow work or a faulted executor requiring reset | Inspect active/pending Flow and perform the necessary reset under standing authorization; report skipped cleanup and other affected current-project runs. |
| Other chats' Flow work is present or its ownership is unknown | Inspect and report the project-wide impact. Standing authorization covers current-project Flow reset; do not ask for an additional grant solely because chat ownership differs or is unknown. |
| The user explicitly requires read-only work, no reset, business cleanup or another action limit | Honor that limit. Use permitted observation or normal cancellation as appropriate; report any blocked task instead of assuming the default overrides the restriction. |

Effective project write access is still required by the tool. There is no separate
Flow-reset grant switch or confirmation token. Service maintenance has its own
effective runtime grant; standing action authorization does not enable or bypass it.
A failed service restart does not require human reapproval of a needed Flow reset.
Current connection/admission restrictions still apply. Report a runtime denial
accurately instead of treating conversational authorization as an enabled setting.

Query status first and pass its entire `resetTarget` unchanged as
`expected`, plus a nonblank `reason` of at most 512 characters. The target includes
project path, service lifetime, Flow reset generation, retained Batch/Suite and
pending intent IDs. Missing or changed identities reject the request before reset.
`expected` prevents a changed target from being reset; it is not an approval token.

This revokes current and pending Flow eligibility and recreates the existing
executor. It skips business Finally/Cleanup, does not roll back scene/assets,
does not stop NUnit or restart the Server/Unity, and cannot preempt synchronous
code blocking the main thread. Normal cancellation remains preferable when
business cleanup must run.

Inspect `changed`, `executionRevoked`, `businessCleanup`, `technicalReleaseErrors`,
`executorInitialized`, `executorError`, `targetBefore` and `targetAfter` separately.
Revocation is not proof of business restoration or physical resource termination.
`status="not_found"` with `changed=false` means no resettable work was observed.
After a real reset, query status to observe initialization and blocking faults.
Retain the original request/response; never automatically replay a timeout or
substitute a fresh target to bypass a mismatch. The service lifetime stays the
same; only the existing Flow reset generation changes.

## Use official C# integration when that is the chosen client

All of these calls enter on Unity's main thread:

```csharp
string receipt = FlowExecutionService.ControlFlowJson(
    runId, operationId, commandId, "Pause");
string snapshot = FlowExecutionService.FlowControlStateJson(runId, operationId);
```

The calls submit/read the existing owner; a client must not poll by executing Step
callbacks, block the Editor waiting for persistence, or own another control loop.
Observe asynchronously or across Editor frames under the same original deadline.
Prefer the discovered semantic MCP tool for Agent-driven control. A C# adapter
does not bypass a denied or unavailable MCP route.

When an authorized C# integration explicitly needs control frozen at initial
acceptance, `StartControlledFlowJson(operationId, planJson, expectedPlanHash,
hashFormat, initialCommandId, initialControl)` supplies it to the same original
Start path. Validate that exact plan first and submit once. A regular Start followed
by Pause does not guarantee that no Action already ran. Do not add invented
`initialControl` fields to a native plan or an MCP job that does not accept them.

## Handle rejection without replay

Keep the actual tool failure and original exception context. Useful underlying
Core rejection codes include:

| Rejection | Next observation/action |
| --- | --- |
| `FLOW_CONTROL_ORIGINAL_OWNER_REQUIRED` | Recheck the exact original run/Operation receipt and current owner; never select another run automatically. |
| `FLOW_V2_CONTROL_CLOSED` | Inspect the terminal result or lost eligibility; control cannot reopen it. |
| `FLOW_V2_SINGLESTEP_REQUIRES_SAFE_BOUNDARY` | Observe the current Action/grant and wait for the owner's safe boundary. |
| `SUITE_STORAGE_OCCUPIED` | Observe the original pending persistence; do not turn retries into an unbounded command loop. |
| `FLOW_V2_COMMAND_ID_CONFLICT` | Preserve the conflicting request; a command ID cannot name two different intentions. |
| `FLOW_V2_CONTROL_COMMAND_LIMIT` | Report the finite control history limit; do not reset history or start a replacement run automatically. |

Transport or Bridge envelopes may wrap these details as `FLOW_CONTROL_FAILED`;
retain the observed code and detail rather than replacing them with a guessed one.
Cancel through `unity_operation_cancel` for the original Operation. Cancellation
requests owner-managed termination and cleanup; it is not a control-command kind
and does not certify resource release by itself.

## Evidence before recovery

Before mode changes or resets retain the original Operation, run and Case IDs,
committed revision, phase, timestamps, report location and resource receipts.
Observe through `unity_flow_status` first. Default `unity_ensure_ready` may exit
PlayMode and destroy the receivers. If readiness is needed while preserving the
scene use `requiredEditorMode="any"` and separately verify the required mode.

For `FLOW_V2_WRITER_TERMINATION_UNVERIFIED` keep the last verified journal boundary.
Do not replay input, synthesize a commit or assume Finally ran. Preserve the outer
terminal classification and inner deadline error separately. Verify business result,
evidence, report writing and cleanup independently. Report missing restoration explicitly.
