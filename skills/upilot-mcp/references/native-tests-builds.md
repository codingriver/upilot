# Native tests and builds

Use this reference for Unity Test Framework discovery/execution, UPilot package
acceptance and standalone builds. Apply the [common contract](common.md) first.
Use `upilot-flow` for business Flow plans; native tests and builds retain their own
execution tools and results.

## Discover the intended native selection

Call `unity_test_list` with the intended `testMode` and the smallest useful selector
group: `testNames`, fully qualified `fixtures`, `assemblies` or `categories`.
Inspect `matchedCount` and the selected names before starting work.

- `testNames` matches discovered leaf full names exactly. For a parameterized
  method, first discover its fixture, select the intended leaf names from
  `selectedTests`, then rediscover that exact `testNames` list. A bare method name
  is not a wildcard for its parameter rows.
- Values within one selector group are combined by union. `matchMode="union"`
  also combines different groups by union; adding an assembly can widen a fixture
  selection to the whole assembly. Use `matchMode="intersection"` when the intent
  is to intersect nonempty groups.
- Omit unused groups. Empty arrays are invalid, not a request to run everything.
  Keep `requireAllSelectorsMatch=true`; an unknown selector or zero matches requires
  correcting discovery, not retrying without filters.
- To bind execution to reviewed discovery, pass the same selectors and both returned
  identities as `expectedSelectionDomain` and `expectedSelectionSnapshotId` to
  `unity_test_run`. The two identity arguments must be supplied together.
- `TEST_SELECTION_STALE` with `runnerStartAttempted=false` means the selected run
  was not started. Rediscover and review the same intended scope; do not broaden it.

For example, to run one fixture inside one assembly, use the same
`fixtures=["MyProject.Tests.InventoryTests"]`, `assemblies=["MyProject.Editor.Tests"]`
and `matchMode="intersection"` for discovery and execution. These names are examples;
use the project's actual discovered names.

## Observe the original run

Keep the `runGuid` returned by `unity_test_run`. Query
`unity_test_results(runGuid=..., detailLevel="summary")` for routine observation,
including after PlayMode Domain Reload or reconnect. `unity_test_status` describes
the current Runner and helps diagnose progress; it does not substitute a newer run
for the recorded one.

For individual leaf results, request `unity_test_results` with the original `runGuid`,
`cursor="begin"` and a bounded `count`, then use each returned `nextCursor`.
Cursor queries cannot be combined with `detailLevel="summary"`. Expand full results
only for required failure or cleanup details.

Report the matching run's authoritative terminal outcome and its actual
passed/failed/skipped counts. Envelope `ok=true`, a returned run ID or a cancellation
acknowledgement is not a passing test result. Require `resultAuthoritative=true`,
`cleanupPending=false` and `cleanupSucceeded=true`, and inspect any unresolved
resources before claiming the run and cleanup are complete. Skipped or unexecuted
tests are not passed tests. Cleanup evidence also requires `cleanupStatus="completed"`,
empty `cleanupErrors`/`unresolvedResources` and no `persistenceError`.

Treat `status="no_tests"` as a distinct terminal result, not a synthetic failing
test and not a passing run when the requested acceptance requires tests.

Use `unity_test_cancel(runGuid=...)` or `unity_test_force_cleanup(runGuid=...)` only
for the exact authorized run. Continue observing that run after the request; an
acknowledgement does not prove the Runner stopped or resources were released.
Reconnect preserves observation of existing work, while a new service lifetime
does not revive old execution eligibility. Do not restart or replay the run to
turn missing terminal evidence into success. Use `upilot-diagnostics` if progress
stops; retain the original identities and failure evidence.

## Package acceptance workflow

Use `unity_upilot_acceptance_run` only when package acceptance is in scope and the
project is authorized by its applicable rules. It accepts the same native selectors
and expected selection identities. `preflightOnly=true` checks preconditions without
creating a Task; preflight success is not acceptance.

A submitted acceptance returns `taskId` and a queued state. Observe the original
Task with `unity_task_status(taskId=..., detailLevel="summary")`, retaining its
reported test run and source identities. Inspect full terminal details as needed:
test outcome, cleanup, compilation evidence and the written summary/artifact hashes
are separate evidence. Do not equate Task acceptance or completion with all gates
passing.

Use `unity_task_cancel(taskId=...)` for an authorized cooperative stop of that Task.
Duplicates are normal ending/not_found responses; unsupported stop remains explicit.
Polling and cancellation do not renew execution or cleanup deadlines. A cleared
queue is not proof of resource termination or acceptance. Observe the original
result; do not resurrect the Task after a service restart or automatically escalate.

The acceptance workflow owns its capture handling. Do not wrap it in a separate
persistent Capture, or stop unrelated/unknown captures to obtain admission.
`stopActiveCaptures` is an action option, not an ownership grant; preserve existing
authorization and inspect preflight when capture ownership is unclear.

Use the [write/compile procedure](editor-operations.md) after source edits. Reuse a
verified compile that covers the current changes; do not force another compile when
no compilation-related code changed. Review the acceptance report's actual source
inventory: `sourceUnchanged=true` covers that inventory, not arbitrary external local
packages or files absent from it. State such coverage gaps instead of claiming full
source verification.

## Standalone builds

Use `unity_build_targets` to inspect available targets, then submit one
`unity_build_start(buildTarget=..., outputPath=..., scenes=...)` for the requested
target and output. Supply explicit scene paths when scope matters; omitted or empty
`scenes` uses the enabled scenes in Unity Build Settings.

`unity_build_status` and `unity_build_cancel` have no public build-ID parameter and
operate on the current build slot. Retain the original request identity and intended
target/output, and verify observed status belongs to that work. If a different or
unknown build occupies the slot, report the ambiguity instead of cancelling it or
resending Start. Matching target/output alone cannot distinguish two submissions
with the same settings; the public slot response has no unique request/build ID.
If a lost Start response leaves correlation unknown, report that limit and retain
the observations. An uncertain Start is not safe to replay.

Build success requires a matching `status="succeeded"` result and the reported
error/warning summary. A timeout or cancel can end observation without preempting
Unity's native build call; do not infer physical work termination from it. Successful
build output alone proves neither application tests nor a package release.
