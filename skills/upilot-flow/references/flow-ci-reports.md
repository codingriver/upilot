# Run Flow in CI and interpret its reports

Read [the execution contract](automation-steps.md) and [Suite composition](flow-suite-authoring.md)
first. Use the existing `upilot_mcp.flow_ci` client when one authorized Flow plan must
produce a CI result. It submits through the same MCP Operation API and observes the
sole executor; it does not launch Unity, install packages, compile Steps or implement
another business runner. Native NUnit/Unity Test Framework tests retain their tools.

## Prepare a complete job

The [shipping CI job](../assets/flow-authoring/shipping-ci.job.json) is a complete JSON
`jobSpec` object. Its top-level `flowPlan` is exactly the plan in
[shipping.flow.json](../assets/flow-authoring/shipping.flow.json): one Case, two
Selection input sets and the registered quote/assertion Steps. Those teaching Steps
are inert text resources until deliberately adapted, compiled and registered in a
project; copying the job does not make them available or authorize execution.

The job file itself has this envelope:

```text
displayName
timeoutSec
pollIntervalSec
consoleCapture.enabled = false
cleanup.requireEditMode = false
cleanup.timeoutSec
flowPlan = one complete native FlowPlan v2 object
```

Supply the object directly to `--job`; do not wrap it in `{ "jobSpec": ... }`.
The current CLI reads JSON, not a native `.flow.yaml` file. It has no `planPath`,
`jobRef`, `selectionIds` or automatic directory-discovery argument. For YAML or a
selected subset, first use its official importer/source validator and embed the exact
returned complete authored plan. C# sources similarly need their frozen prepared plan.
Use the source-specific guides before composing this job.

Keep the submission envelope named `.job.json`; it is not a Flow Runner source.
The embedded or separately maintained test source still follows `.flow.json` /
`.flow.yaml` naming. Do not put the envelope in the Runner list as if it were a plan.

The example declares `timeoutSec: 600`, `pollIntervalSec: 1`, a 30-second cleanup
budget and `flowPlan.budget.totalMs: 500000`. Operation timeout must cover Core's
complete budget; use the compiler result for the actual selected plan. Omitting the
Operation timeout lets validation select its supported default. Keep outer Capture
disabled because Flow Case Capture belongs to Core. Keep mode changes explicit in
the plan rather than relying on an implicit EditMode cleanup.

Do not supply `stepPlan`, `suitePlan`, or handwritten `startCall` / `statusCall` /
`cancelCall`. Core supplies `expectedPlanHash` and `hashFormat` in the validated
`normalizedJobSpec`; do not invent a hash. If these fields are deliberately pinned,
they must be supplied together and match that exact Core validation.

## Invoke the existing client

Before an authorized run, verify the exact Unity project, the project's connected
Streamable HTTP endpoint, Step catalog and fresh execution admission. Use the Python
environment that already provides the UPilot MCP client. A Python installation on
a separate CI machine cannot copy project-local artifacts unless that machine can
read the verified Unity project paths returned by the endpoint.

Replace the project path, endpoint and input/output paths below with the selected
environment's values. Use a new output directory per submission so an older receipt
cannot be mistaken for the current job.

```powershell
python -m upilot_mcp.flow_ci `
  --url 'http://127.0.0.1:<PROJECT_PORT>/mcp' `
  --project '<EXACT_UNITY_PROJECT>' `
  --job '<INPUT_DIR>/shipping-ci.job.json' `
  --output '<OUTPUT_DIR>/shipping-ci' `
  --observe-timeout 900
$flowExit = $LASTEXITCODE
```

`--project`, `--job` and `--output` are required. The endpoint default is port 8011;
pass the actual project endpoint explicitly. `--observe-timeout` defaults to 3600
seconds and must be finite and positive. It is the client's fixed observation
window, not a replacement for Flow/Operation/cleanup budgets. A shorter observation
window can expire while the original operation is still running.

The client initializes MCP, checks the exact project and connection, reads the
catalog, preflights the complete job and persists the normalized validation. It
writes Start intent before its single `unity_operation_start` call, then observes
`unity_operation_status` for that original identity. Start still performs ordinary
server/Core revalidation and runtime admission; do not depend on an exact internal
validation-callback count. At terminal state it collects declared artifacts and
verifies their bytes, hashes, identities and summary relationships.

The command executes a real test when run. Authoring this guide or checking the
job's JSON does not provide permission or evidence for that execution.

## Preserve exit status and uncertain execution

| Exit code | Meaning |
| --- | --- |
| `0` | Successful authoritative result with verified cleanup/evidence, written reports and consistent parent/child identities. A correctly declared and matched expected failure can contribute `SucceededWithWarnings`; its original failure remains in the reports. |
| `1` | Observed business failure, cancellation or timeout whose required cleanup, reports and evidence are sufficiently verified to classify it. Later unstarted Suite members can remain `NotRun`. |
| `2` | Invalid input, failed preflight/admission, connection/identity problem, incomplete cleanup/evidence, corrupt or missing artifacts, inconsistent reports, or another unverified result. It is not a passing or fully classified business result. |

Argument-parser usage errors also use the usual nonzero CLI failure behavior.
Keep the captured `$flowExit` as the CI job's final exit code after publishing
diagnostics. Do not use `continue-on-error`, a later successful upload, or JUnit's
presence to replace it with zero.

The client records `sendState: sent_unknown` before dispatch. A lost Start response
can leave execution uncertain even without a returned `operationId`. Preserve
`ci-result.json`; inspect its original identity and server evidence. Do not rerun
the CLI automatically to obtain a fresh response: that would submit a new operation.
An observation timeout does not automatically cancel, restart or extend the original
operation. Any separately authorized cancellation uses the original Operation API.

### Continue an interrupted observation

Keep the original directory intact. If the client loses its connection, retain
`ci-result.json` and any `ci-interruption.json`. A failed atomic replacement
can leave a newer snapshot in `ci-result.tmp`. Use that file only when the
client explicitly reported a complete unpublished snapshot and it contains
the original Start response. Avoid holding the live file open on Windows.

Once the same Editor service is ready, supply the same job and a new output
directory. This command only observes and collects the original operation.

```powershell
python -m upilot_mcp.flow_ci `
  --url 'http://127.0.0.1:<PROJECT_PORT>/mcp' `
  --project '<EXACT_UNITY_PROJECT>' `
  --job '<INPUT_DIR>/shipping-ci.job.json' `
  --resume '<OUTPUT_DIR>/shipping-ci/ci-result.json' `
  --output '<OUTPUT_DIR>/shipping-ci-observation'
```

The client checks the project, job, original validation and Start identities,
known run identity, and server lifetime when available. It retains the original
observation deadline. An expired or incomplete receipt, changed identity, or
an Editor still reconnecting returns exit code 2. Preserve the original evidence.
For an unknown Start outcome use the original-ID status and artifact tools when
an ID is available. Never edit a receipt to create an ID or extend a deadline.
Python integrations can pass the same evidence to `run` or `run_session` as `resume`.

## Read the authoritative dimensions

`<OUTPUT_DIR>/shipping-ci/ci-result.json` is the client's evidence record. It retains
the job, validation, Start response when received, original Operation/Run identity,
last state, collection, exported declarations, exit code and any observed error.
Failures before a connection or valid job can leave only a minimal error record.

| Evidence | What to inspect |
| --- | --- |
| Operation identity | `operationId`, `originalRunId`, terminal state and matching summary identities |
| Validation | `validation.data.normalizedJobSpec`, Core plan hash, complete budget and diagnostics |
| Business | Parent outcome plus each `caseRuns` status, original status and failure code |
| Cleanup | `cleanupSucceeded`, `cleanupPending`, `cleanupOutcome` and unresolved resources; declared Finally execution alone does not prove restoration |
| Evidence/report | `evidenceOutcome`, `reportOutcome`, artifact collection errors and verified byte/hash declarations |

The native parent summary is version 2. Its `caseRuns` describe selected Case
occurrences; the report's `rowId` corresponds to the authored `selectionId`.
Each committed Case points to its own version-1 child summary. The child summary's
`cases` collection is the Step-occurrence projection, not another Suite membership
list. Use those child details to find the first failed Step, its inputs, error and
cleanup result. Preserve skipped/unstarted work and expected-failure original status.

When a Case supports both inspection and regeneration, make the mode a typed Case
input and check its effective value for the executed test item. A pass with
`regenerate: false` covers inspection, not generation. Do not silently switch the
input during migration or run the writing branch just to fill a coverage gap.
For tests affecting real Editor state, report business outcome, declared resource
release and [Editor restoration](flow-fixture-helpers.md#interactions-with-the-real-editor)
as three separate findings; a `Verified` cleanup is not a scene comparison.

The client rejects inconsistent plan hashes, changed Case/Selection order, mismatched
parent/child identities and missing committed child summaries. It copies only
explicitly declared, contained project files whose actual byte length and SHA256
match the declaration. A directory scan, an old report with the same name, or a
generated compatibility export cannot replace those facts.

## Publish reports from their returned declarations

`ci-result.json.exported` maps artifact keys to their copied `path`, original `source`,
`bytes` and `sha256`, retaining `artifactKind` and `instanceId` when supplied.
Copied filenames receive an index prefix; keys such as `attachments[3]` depend on
the actual artifact set. Do not hard-code a report directory, attachment index or
filename to find JUnit.

For a native Suite, choose the exported entry with `artifactKind == "junit"` and an
empty/missing `instanceId` for the Suite-level JUnit report. Child JUnit declarations
carry their Case-instance prefix. Require exactly one matching root entry before
passing its returned path to the CI test-results publisher. This read-only example
selects the path from an existing receipt:

```python
import json
from pathlib import Path

receipt = json.loads(Path("<OUTPUT_DIR>/shipping-ci/ci-result.json").read_text(encoding="utf-8"))
reports = [item for item in receipt.get("exported", {}).values()
           if item.get("artifactKind") == "junit" and not item.get("instanceId")]
if len(reports) != 1:
    raise SystemExit("A unique declared Suite JUnit report is unavailable; retain diagnostics.")
print(reports[0]["path"])
```

A normal CI integration runs the command once, captures its exit code, retains
`ci-result.json` and the copied `artifacts` directory even on failure, publishes the
declared JUnit path when available, then exits with the captured Flow code. Missing
JUnit after an early failure does not erase that failure. Artifact publication
settings must preserve a failing execution status.

Suite JUnit records one testcase per selected Case occurrence; `NotRun` is skipped.
It also exposes original/expected-failure status and result dimensions in diagnostic
output, and can add an infrastructure testcase when Suite finalization fails.
Use it for CI presentation alongside the verified summaries and exit classification,
not as a substitute for cleanup/evidence inspection.

The example job and these commands are teaching resources. JSON/envelope checks,
CLI API inspection and report-schema review do not establish an official validation,
Unity compilation, business run or CI acceptance. Record each only from actual evidence.

## Current run layout and record references

Each run or source batch writes `Logs/UPilot/Flow-yyyy-MM-dd_HH-mm-ss/`.
A standalone Suite uses `report-<Suite subtitle or name>.jsonl` (subtitle first).
A new source batch appends every Suite to one `report-batch.jsonl` from the start.
Use `suiteHeader.value.title` and `ordinal` for display, `suiteRunId` for identity,
and the original verified record ranges for reads. The final `batchResult` lists
all selected items, including failures or skips without a Suite; the batch's
`reportSummary` refers to that row. A partial stream alone does not establish
batch completion. There is no separate `summary.json` for new batches. Layout 6
retains the original publication index and named/numbered Suite files.
Local Runner JUnit is opt-in; CI keeps JUnit. Execution recovery uses
`execution/<suiteRunId>/{plan.json,journal.jsonl,resources.jsonl}`. A verified
empty Capture range is distinct from an absent Capture or a missing declared
segment; a missing declared segment is an error. Detailed performance recording is opt-in in the Flow
settings, independent of diagnostic verbosity. Enable it before performance acceptance.

Use artifact declarations instead of guessing Case filenames. A report record has
`referenceVersion=1`, `offset`, `bytes`, range `sha256`, `recordId`, `recordType`,
`suiteRunId`, `runId` and `executionCommit`. Verify the exact bytes and all identities;
unwrap `value` only after verification. Later records may grow the file without
invalidating a completed Case. A whole-file hash cannot verify a record reference.
Export only declared records and their explicit journal/plan/resource/Capture
dependencies; preserve mapping for offline reading and never scan the run tree or
copy private credentials. Formats 2/3/4 remain readable with their original contracts.

Keep execution files for recovery and retain merged reports and Capture/Snapshot
artifacts for verification and export. For a previously verified Capture, normal
Case/Suite finalization checks the reference, session header and declared range;
it does not rescan the body of `unity.log` or repeat Step assertions. The Suite
follows each Case's `runId`, not a byte range spanning multiple Cases. An unknown
reference or independent evidence audit can still require segment readback.
Only `flow.log` is disposable process diagnostics; it does not prove business
success or resource release. Do not delete evidence during a run. Retention owns
only the exact registered completed run, never the entire `Logs/UPilot` directory.

## Diagnose long acceptance by stage

Record separately preparation/compile, dispatch, business, cleanup, Capture
verification, policy evaluation/encoding, checkpoint/report persistence and client
observation time. Use existing journal and native receipts; wall-clock time between
chat messages cannot identify a slow business Step. `checkpoint.performance` exposes
aggregate commit costs, including evidenceFreeze, workerTransform and transformedValidate.
Its total also includes scheduling and adoption; a partial aggregate is not a full run.

Start with `captureVerificationMode` and `captureVerificationReason` in the Case
report: `writerReceipt` reused the writer's seal; `fullReadback` independently
verified the declared segment. Distinguish `captureFullReadbackBytes` from
`capturePolicyReadBytes` (candidate ranges read for rules) and `captureSealHashReadBytes` (sealing).
Zero native readback bytes does not mean the policy or seal read nothing. See
[Console Capture scope](flow-policies-fixtures.md#choose-a-console-capture-scope).

For large-Capture regressions, retain record/byte counts, exact segment order, hashes,
loss counters and the original deadline. A normalization microbenchmark establishes
only that stage. Require the full real run's Capture verification, policy, report
write/readback and terminal cleanup to pass under the existing shared finalization
budget before calling the timeout fixed. Keep failure evidence and compare like loads.

Classify failures before repair: stale/incorrect test expectations require a minimal
Case correction; business errors require the business owner; checkpoint, permit,
late-result, resource-release or report defects require Flow/UPilot fixes. Reports
and resource safety remain independent. An unverified report may not become success;
a verified task-local failure must not be promoted into an unrelated executor fault.

Freeze selected IDs and expected outcomes in the task's existing coverage ledger.
Run the smallest regression first, then resume remaining compatible selections.
Keep intentional failure/timeout cases explicit and terminal cases last when their
contract requires it. Grouping must retain project-required cold starts and ownership;
never introduce a shared fixture solely to evade those rules. Poll bounded summaries
by original ID; collect full detail when the stage/failure changes, and declared
artifacts at terminal. Batch related code and test changes into one saved write batch
when feasible, observe its correlated compile, and avoid unrelated broad revalidation.

## Complete-pipeline performance gate

Keep correctness and performance as separate acceptance results. For an authorized
Core optimization, use this sequence and stop escalation at the first failed gate:

1. Freeze a baseline before C# edits: project/endpoint, Unity version, source commit
   and hashes, compile identity, authored plan, compiled hash/revisions, mode, focus,
   Capture/report policy, polling and original budgets. Keep the same short/long
   selections and repeat order. Different compiled revisions can legitimately change
   the compiled hash; record this without changing authored behavior.
2. Batch related code and direct contract changes, then require correlated verified
   compilation. Test changed ownership, strict validation, cancellation, original
   deadlines, once-only callbacks and cleanup before measuring speed. Fake framework
   fixtures remain isolated; never execute real business Steps through a custom runner.
3. Run the frozen plan through the official owner. Measure each complete assertion
   from admission to finished cleanup, and retain median/P95, Suite wall time, report
   finalization, commit/byte counts and early/late-step growth. Include short and longer
   Cases so history cost cannot hide behind a microbenchmark. Retain repeated samples;
   never select only the fastest run. Agree the numerical target before comparing.
4. Require matching business outcomes, verified cleanup/evidence and full declared
   artifact collection with byte/hash checks. A microbenchmark or partial report is
   insufficient. Check dropped samples and reload discontinuities. `phase` and `reason`
   partition observed time independently; `storage`, `span` and `callback` overlap and
   cannot be added to obtain total wall time. Completed-Case performance detail lives
   in its frozen report; later Suite totals can roll up that detail to bound memory.
5. Only after both gates pass, run representative project cases selected by changed
   paths: ordinary assertions/persistence, resource release/Finally, mode transitions,
   and the relevant business behavior. Preserve cold starts and negative-case budgets.
   Expand coverage only for a new failure, changed shared path or explicit full-suite
   requirement. Do not repeat unaffected long battle runs after every local edit.

Maintain the existing task ledger with source/compile/run identities, failed gate,
repair owner and invalidated selections. An executor scheduling or serialization
defect is fixed in Core/Integration; business behavior belongs to the project;
selection and staged verification belong to the Skill. A failed performance target
requires measured diagnosis, not increased Step/Finally/report timeouts, skipped
durable writes, relaxed hash checks, extra polling loops or automatic recovery.

Keep measured runs and time-sensitive acceptance isolated from unrelated Unity
main-thread work. Source validation, catalog scans and integration synchronization
can delay Steps even when read-only; finish these before Start, then observe only
the original run. Record any overlap and retain the affected failure instead of
treating it as a comparable performance sample. Also record diagnostic collectors
and their observer effects; stopping a Capture or reloading scripts does not prove
that process-wide instrumentation has been undone. Unsupported measurements remain
unavailable. A clean-process comparison uses standing task authorization and the Editor recovery
procedure when needed, without another user confirmation.

These instructions do not authorize new tests, native NUnit, focus changes, service
maintenance or another project. Reuse the task's existing authorization and original
receipts. If comparable pre-change evidence is missing, state that limitation and
report current measurements without inventing a before/after speedup.

## Round timing tables

Use the shared [performance report contract](../../upilot-diagnostics/references/performance-capture.md#round-timing-tables).
Export the original verified timing artifacts and derived Markdown/linked detail CSV together. Keep the link relative and intact when archiving or copying a report; a generated table does not replace original outcomes or verification. If Markdown was not requested at execution, export the frozen Suite or batch from the Runner instead of replaying it.
