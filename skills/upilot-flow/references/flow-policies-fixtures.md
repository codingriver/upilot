# Flow policies and shared fixtures

Read [the shared execution contract](automation-steps.md) and
[Suite composition](flow-suite-authoring.md) first. Use the ordinary independent
Case model unless the business scenario requires a supported policy or shared UI
fixture. These declarations are part of the complete native FlowPlan v2 and its
validated hash; they do not introduce another execution owner.

## Start with a narrowly scoped policy

The complete [JSON policy example](../assets/flow-authoring/shipping-policy.flow.json)
and equivalent [native YAML](../assets/flow-authoring/shipping-policy.flow.yaml)
reuse the [shipping teaching Steps](../assets/flow-authoring/ShippingFlowSteps.cs.txt).
They quote the inclusive free-shipping threshold and assert the independent fee 0.
The first unconditional Action starts the Case's Console Capture. A `deny` rule
additionally rejects a specific unexpected Warning from the quote Action; ordinary
unmatched Error/Exception/Assert records remain diagnostic and do not fail the Case. The example
does not add logging to the teaching quote or register Steps when installed.

Its three Actions reserve 10000+1000 ms for Capture and 1000+1000 ms for each
quote/assert Action. Those 15000 ms cover actions, not the whole plan. Add the frozen
Case/Finally, dispatch and evidence/report reserves as described in [Suite budgeting](flow-suite-authoring.md).
The declared 240000 ms cap is finite. The official compiler remains authoritative.
Capture is executor-owned; the resource-free quote/assert Steps need no business
Finally actions. Use Operation `consoleCapture.enabled=false` for a Case-owned Capture.

## Declare Console expectations with logPolicy

Flow diagnostic `LogLevel` is separate from Case `logPolicy`. Choose Debug/Info/
Warning/Error in project Flow settings or override `LogLevel` for a run; Info is
the default. An explicit level wins over legacy runtime `EnableVerboseLog=true`
(Debug), then project defaults. Legacy project verbose=true maps to Debug until
an explicit project level is saved. Accepted runs freeze their level through Reload.
Info keeps Suite/Case boundaries; Debug adds Case phase changes and Step diagnostics.
The independent project setting **Advanced settings → Flow → 采集性能明细** defaults off.
New batches freeze it once; standalone Suites freeze it at admission, including MCP and CI.
Only an enabled run collects detailed phase/storage/callback samples. Ordinary start/end
times and raw Console evidence remain available. Debug does not enable sampling.

`logPolicy` belongs to a Case definition. It is an ordered array with these fields:

| Field | Meaning |
| --- | --- |
| `id` | Required nonblank rule identity; unique after policy ID normalization |
| `action` | `allow` or `deny`; omitted means `allow` |
| `levels` | Optional selection from `Log`, `Warning`, `Error`, `Exception`, `Assert` |
| `messageContains`, `stackContains` | Optional literal, case-sensitive substring filters |
| `messageRegex`, `stackRegex` | Optional culture-invariant regular expressions with bounded evaluation |
| `phaseIds` | Optional `Normal` / `Finally` scope |
| `nodeIds` | Optional IDs of Action definitions in this Case, including Finally Actions |
| `maximumCount` | Integer >= -1; omitted/-1 is unlimited; a nonnegative value caps an allow rule |

Selectors within a rule combine as constraints. Empty selector lists impose no
restriction. Prefer phase/node plus an exact business message over a broad regex.
Rule IDs, level names, phase names and Action selectors use the framework's policy
ID comparer; message substrings retain ordinal case-sensitive matching.

A matching deny rule wins over an allow rule. Within each action category the first
matching rule decides the record. Counts cover the entire Case activation, including
repeated occurrences of a loop node. An allow count over its limit blocks the extra
records. `maximumCount` is not a minimum-count assertion and does not require any
message to occur. A deny rule blocks every match regardless of that count field.

A nonempty policy requires a [Case Capture](#choose-a-console-capture-scope). `nodeIds` refer to
Action `nodeId`, not `caseId`, `selectionId` or occurrence IDs. Unknown/ambiguous
selectors, duplicate rule identities or invalid regexes fail validation. Keep all
original red Console errors and stacks: allowing an intentionally expected record
changes its test classification, not its visibility or retained evidence.

An allowed message does not forgive a failed assertion, timeout, missing Capture
page, lost records or an unverified release. Check policy validity, evidence
completeness and blocked-record counts separately. A deliberately scoped diagnostic
Warning emitted by the service retains the framework's diagnostic-only treatment;
text that merely resembles it receives ordinary business-log classification.

## Choose a Console Capture scope

Omit Capture if no assertion, Case rule or diagnostic needs Console logs. When
used, start it once with `upilot.console_capture_start` as the first unconditional
Normal Action, outside branches and loops. The executor stops it after Finally;
do not start or stop a Capture per Step. Seal verification is separate from a
business assertion.

| What do you need to prove? | What to use |
| --- | --- |
| Nothing about the logs; retain them for diagnosis | Leave `arguments: {}` (equivalent to `{"verification":"auto"}`). With a valid writer receipt, a Case with no rules (or only unlimited level-based allow rules) uses headers and counts without rereading messages or stacks. `record-only` describes this use; it is not a `verification` value. |
| One action produced an event a specific number of times | Prefer a structured business result if available. If the log is the signal, query the **producing occurrence** and assert its count, as below. A successful query by itself does not assert a match. |
| A rule applies throughout a Case | Use the frozen Case `logPolicy`. `auto` follows the evidence the rule needs, not Flow `LogLevel` or an Error threshold. A deny or count limit based only on level and scope uses headers/counts. Message or stack filters read candidate ranges; an unscoped text rule may need the whole Case. A Step count does not discharge a different Case rule. |
| Independent verification of the saved bytes | Set `arguments: {"verification":"full"}` to reread the **declared Capture segment**, not the entire shared `unity.log`. `auto` may also require strict readback if a receipt is unavailable or the file has changed. Neither mode forgives lost records, truncation or wrong ownership. |

**Example: A emits a marker; B checks it occurred exactly once.** Have A
(`console_emit`) publish `context.InstanceId` as `occurrenceId` and its marker
text as `marker`. Bind B to those outputs (native YAML Action fragment):

```yaml
stepId: upilot.console_query
arguments: {logType: Log}
bindings:
  rangeOccurrenceId: {output: {nodeId: console_emit, scope: currentCase, path: /occurrenceId}}
  contains: {output: {nodeId: console_emit, scope: currentCase, path: /marker}}
```

Assert B's `complete == true` and `count == 1`. `maximumCount: 1` also allows
zero. Use A's occurrence ID, not its static `nodeId`, even within a loop.
Without a range B starts at **B's own start**, so it can miss A's event.

Bookmarks are `[start, end)` within the same Capture session and segment. As an
alternative to `rangeOccurrenceId`, use `fromSequence` and `toSequenceExclusive`;
do not mix the two selectors. An omitted upper bound or `-1` freezes the latest
boundary once; `0` is a real exclusive bound. A verified empty range contains
zero records; a missing bookmark or an incomplete read is **not** zero.

## Declare expected Case errors

For a negative Case, declare only `expectedErrorCodes`: unique nonblank,
case-sensitive stable error codes. Omitted or `[]` keeps ordinary success/failure
behavior. Errors are matched from structured results, never from log text.

```json
{
  "expectedErrorCodes": ["STEP_CLEANUP_TIMEOUT"]
}
```

This fragment belongs inside a complete native JSON/YAML Case definition. Concise
YAML places it at the root, applying to each generated data-row Case. C# callers
use `FlowPlanBuilder.SingleCase(expectedErrorCodes: ...)`.

At Case archival, an original `Failed` or `TimedOut` result becomes `Succeeded`
when its primary error and every additional Step/Case error match the declared
set, framework resources are verified released, the report is written, and there
is no executor ownership failure, cancellation, compilation or explicit force-stop.
An expected error that never occurred fails with `SUITE_EXPECTED_FAILURE_NOT_OBSERVED`.
Unmatched errors preserve their original failure/timeout. The array lists permitted
codes; it does not require every listed code to occur.

Cleanup and Finally faults may be declared. A shutdown-cleanup fixture that first
reaches its Case deadline and then its Finally deadline declares both
`FLOW_CASE_TIMEOUT` and `FLOW_FINALLY_TIMEOUT`. Matching never resumes skipped
callbacks or extends the original deadlines. A hard Finally-total stop can complete
an entirely finished Suite as passing; unstarted Cases remain unexecuted and cannot
make that Suite pass. Missing Snapshot evidence or unverified framework release
cannot be excused by declaring an error code.

Case reports preserve `originalStatus`, `businessOutcome`, `cleanupOutcome`,
`evidenceOutcome` and the full original `faults`; `expectedFailureMatched` marks
acceptance. Thus an intentional cleanup fault can retain `Unverified` in the Case
while passing its declared negative test. Suite cleanup/evidence aggregation accepts
that verified negative-test disposition; it does not rewrite the child's facts.
The Runner displays `通过（符合预期）`, and CI checks the original child report,
release evidence, complete error inventory and artifact hashes before passing.
Original error logs and stacks remain visible.

`expectedResult` remains accepted for existing plans (`Succeeded`, `Failed`,
`TimedOut`). `Failed` and `TimedOut` both express a negative expectation governed by
error codes; exact raw status equality is no longer required. Both need nonempty
codes, while explicit `Succeeded` forbids codes. Frozen canonical bytes/hashes and
historical results are preserved, including old matched `SucceededWithWarnings`.
The failure/pause/Finally path still runs before matching; expectations do not replace
independent assertions about Busy release, pause behavior or skipped callbacks.

With Capture, independently specify any intentionally expected Console records
using narrow `allow` rules and justified counts from the actual logger contract.
The shipping adapter and executor can both report a failure; do not assume one
error code means exactly one Console record. The positive policy example uses no
allow rule and explicitly has `expectedErrorCodes: []`. Never enlarge an allow
scope or count simply to make a negative run pass. Retain unverified observations.

## Freeze effective executionPolicy

Ordinary native plans may omit `executionPolicy`. When present, its contract is
`upilot.flow.execution-policy/2`, and every field below is required:

| Field | Contract |
| --- | --- |
| `contract` | Exact current contract string |
| `configurationPolicy` | Exact `project-defaults` |
| `configurationIdentity` | Lowercase 64-character SHA256 of the captured project defaults |
| `runOptions` | Complete typed object described below |
| `sourceGroups` | Nonempty ordered groups, each exactly `sourceId` and nonempty `selectionIds` |

`sourceId` values are unique. Flattening all groups' selection IDs must exactly
equal the plan's Selection IDs in accepted order: a complete contiguous partition,
with no omission, duplicate or arbitrary reordering. A source group is distinct
from a shared fixture group and does not create shared resources.

`runOptions` accepts all of the following fields, with exact spelling and case;
it does not accept a sparse patch or unknown options:

| Type | Required fields and bounds |
| --- | --- |
| Boolean | `Headed`, `DebugOnFailure`, `StopOnFirstFailure`, `ContinueOnStepFailure`, `ScreenshotOnFailure`, `RequireOfficialHost`, `RequireOfficialPointerDriver`, `RequireInputSystemKeyboardDriver`, `Unattended`, `EnableVerboseLog`, `GenerateSingleReport` |
| Integer | `DefaultTimeoutMs` 100..600000; `PreStepDelayMs` 0..60000; `PauseTimeoutMs` 0..3600000; `CaseIndex` and `TotalCases` 0..2147483647 |
| String | `ReportOutputPath` nonblank; `ScreenshotPath`, `ExecutionSource`; `PauseTimeoutPolicy` exactly `manual`, `auto_abort` or `auto_resume` |

Use the official concise-YAML aggregate importer or applicable client to capture
project defaults and resolve all effective options, then retain the returned
authored plan/policy unchanged. Project defaults may force verbose logging, a
headed pre-Step delay or required official/input capabilities; inspect override
diagnostics and the returned values. Output paths must remain within the project.
Do not invent a configuration hash, use a dummy hash from an example or compute it
from raw configuration-file bytes: the producer hashes its canonical defaults
projection. At Start, a changed defaults identity rejects with
`FLOW_YAML_PROJECT_DEFAULTS_CHANGED`; explicitly prepare/validate again instead of
patching the identity into an old accepted plan.

Some important option semantics are narrower than their names suggest:

- `ContinueOnStepFailure` may advance later Normal work only after verified cleanup
  and a supported non-hard failure/timeout. It preserves the failure result. It
  cannot bypass hard Finally failure or resource/evidence faults.
- `continueOnCaseFailure` is a separate native root field, defaulting to `true` in
  new authored plans. Prefer `true` for independent Cases; explicitly set `false`
  only for a required stop-on-failure scenario. It governs admission of later
  selected Cases under the Suite's safety and finalization conditions, and never
  converts an unexpected failure into success. Previously compiled snapshots retain
  their frozen policy and hash, including the historical omitted=`false` encoding.
- `StopOnFirstFailure` evaluates at an accepted source-group boundary; it is not a
  request to interrupt arbitrary in-flight work.
- `Headed` with `DebugOnFailure` can pause after a supported Normal failure once
  cleanup is verified. Failure-pause behavior uses the frozen options and original
  Case/Suite deadlines. It grants no extra time. Unattended timed policies may
  automatically resume or request cancellation as declared; this is not a retry.
- `RequireOfficialHost`, `RequireOfficialPointerDriver` and
  `RequireInputSystemKeyboardDriver` require compatible declared fixture/provider
  coverage. They never authorize package installation or synthetic fallbacks.
- `ScreenshotOnFailure` and report options retain the exact owner, destination and
  evidence contracts. `DefaultTimeoutMs` is an authoring default, not permission to
  replace already frozen Action budgets. `CaseIndex`, `TotalCases` and
  `ExecutionSource` retain caller/report context.

For a single C# occurrence or a cross-Step state override, use [scoped fixture helpers](flow-fixture-helpers.md), not a Suite group.

## Declare a runtime shared fixture

Only introduce `fixtureGroups` when selected Cases intentionally share a real UI
Host/session. The shipping policy teaching file needs none. For a real UI Suite,
the following is a complete single-group root field to adapt; the two named
Selections must already exist in this order. Replace `typeName` with the exact
compiled, approved project EditorWindow type. The sample project type is not a
provided implementation, and this declaration does not authorize creating it.

```json
{
  "fixtureGroups": [{
    "contractVersion": 2,
    "groupId": "shipping-editor",
    "selectionIds": ["shipping/below", "shipping/threshold"],
    "host": {
      "kind": "EditorWindow",
      "typeName": "Project.Editor.ShippingWindow, Project.Editor",
      "acquisitionPolicy": "CreateOwned",
      "closePolicy": "CloseOwned"
    },
    "uiSession": {"providerId": "unity.ui-elements/1"},
    "sharedStateSchema": {
      "type": "object", "properties": {}, "additionalProperties": false
    },
    "sharedStateDefaults": {},
    "budget": {"acquireMs": 10000, "releaseMs": 10000},
    "lifecyclePolicy": {
      "version": 1,
      "providerId": "unity.editor.ui-elements/1",
      "acquire": [
        {"key": "host-baseline", "resource": "Host", "operation": "Prepare", "arguments": {}},
        {"key": "host-create", "resource": "Host", "operation": "Create", "arguments": {}},
        {"key": "host-show", "resource": "Host", "operation": "Show", "arguments": {}},
        {"key": "session-create", "resource": "UiSession", "operation": "Create", "arguments": {}},
        {"key": "session-bind", "resource": "UiSession", "operation": "Bind", "arguments": {}},
        {"key": "session-observe", "resource": "UiSession", "operation": "Observe", "arguments": {}}
      ],
      "release": [
        {"key": "session-detach", "resource": "UiSession", "operation": "Detach", "arguments": {}},
        {"key": "session-dispose", "resource": "UiSession", "operation": "Dispose", "arguments": {}},
        {"key": "host-close", "resource": "Host", "operation": "CloseOwned", "arguments": {}}
      ]
    }
  }]
}
```

The ordinary UIElements provider IDs in this example are real built-in IDs. Its
native Host type, actual current capability and permitted side effects still need
project-specific verification. Official UI SDK/InputSystem providers require
their own complete explicit setup/teardown sequence and dependencies; replacing
only a provider ID does not supply that lifecycle. Prefer the supported fixture
client/importer to compose their exact operations and inspect the returned plan.

Fixture authoring constraints:

- Use runtime `contractVersion: 2` with `lifecyclePolicy.version: 1`. Definition-only
  contract 1 is retained but does not establish runtime support; do not mix contract
  versions in a Suite.
- Group IDs are unique. Members form a nonempty contiguous ordered Selection
  interval. Groups follow accepted order and cannot overlap or claim a Selection
  twice. Not every Selection must belong to a fixture group.
- `host.kind` is `EditorWindow`. `CreateOwned` and `ReopenFrozenMatches` declare no
  fabricated `windowHandle`, and choose `LeaveOpen` or `CloseOwned`. `BorrowExact`
  requires an actual current domain-qualified handle and chooses `LeaveOpen` or
  `Detach`; borrowing never grants close rights. `ReopenFrozenMatches` needs the
  exact pre-authorized frozen close set before creation; it is not a search fallback.
- `sharedStateSchema` is an object schema; `sharedStateDefaults` is an explicit
  complete object satisfying it. Shared state is not a cross-Case output binding.
  Use the public fixture context/snapshot and original committed write API with
  activation identity and expected revision; never mutable static state.
- Operation keys are unique across acquire/release, at most 128 characters each;
  acquire has 1..256 operations and release has 0..256 at the structural boundary.
  Runtime validity additionally requires complete acquisition/binding and teardown.
  Each operation freezes an explicit arguments object and belongs to the closed
  Host/UiSession operation allowlist.
- The plain provider requires first `Host/Prepare`. Owned acquisition contains one
  `Host/Create`, then session creation and one binding. Release detaches and disposes
  the session before Host teardown. Borrowed acquisition has no Host/Create; Host
  detach/close rights must exactly match the declared close policy.

The Suite parent acquires the fixture before its first member, retains and verifies
the same native leases across members, then releases at the group boundary or a
supported ending boundary. Case Finally still owns that Case's business restoration;
it must not close the parent fixture. `budget.acquireMs` and `releaseMs` are positive
fixed reserves added once per group to the complete Suite estimate, with finite
control work for every explicit operation. The example adds 20000 ms to a plan's
existing complete budget; it does not replace Case cleanup/evidence/report reserves.

Failure during acquisition/release or an unverified lease freezes fixture effects
and prevents later Cases from starting as required. Preserve the parent report's
activation, cleanup status and unverified resource inventory. Reload recovery only
observes original retained leases; it does not recreate a window, rerun setup or
automatically dispose uncertain resources. A valid declaration or provider match
is not verified live ownership.

## Validate and report the policy actually used

Validate the complete chosen JSON/YAML source through the official source validator,
then inspect diagnostics, deferred argument checks, execution support, the returned
authored plan and its hash. An existing Step/source file or structurally valid fixture
does not prove that project code, provider or runtime admission is available.

When execution is authorized, submit that exact complete plan once and observe its
original operation/run identities. Retain the original failed Case status as well
as any expected-failure classification. Report business outcome, log policy,
Capture completeness, Finally, parent fixture release and report verification
separately. The guides and teaching files are authored resources; parsing, text
review and budget calculations are not Unity compilation or business acceptance.
