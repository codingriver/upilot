# Compose a FlowSuite

Use [policies and fixtures](flow-policies-fixtures.md) for detailed shared-group,
execution/log/expected-error contracts. Use [run control](flow-run-control.md) for
an existing Suite's Pause/Resume/SingleStep, and [CI and reports](flow-ci-reports.md)
when its complete plan is submitted by an automated pipeline.

Read [the shared Flow contract](automation-steps.md) and
[Case design](flow-case-authoring.md) first. Prefer JSON, then YAML, then a pure C#
plan builder. A Suite is the selected Case/input occurrences in one complete native
FlowPlan v2; it does not require another runner, NUnit wrapper or Suite subclass.

## Native source field and compatibility

Write native JSON/YAML plans with top-level `suite`. Use the execution item array
for the defaults, or the object form to set a Runner group or a Finally policy.
The legacy top-level `selection` remains an array
alias. Keep `schemaVersion: 2`. Exactly one field must be present: declaring both
is `FLOW_SUITE_ALIAS_CONFLICT`, including when one is null or both are equal.
The execution item array must be present and nonempty (`suite`, `suite.items`, or
`selection`). Existing readers that predate grouped Suites need an upgrade before
using the object syntax; existing array sources require no migration.

`group` is optional on the `suite` object only. It accepts Han characters, English
letters and spaces. Outer whitespace is ignored; missing or blank is ungrouped.
Runner matches English letters without regard to case (`Smoke` and `smoke` share
one group); names are not translated (`Smoke` and `冒烟` differ). Case definitions
and execution items do not carry `group`. In the Runner, groups organize the
Suite tree. The Case view can filter to definitions referenced by a Suite group;
that view still runs Cases with default parameters, not the Suite's execution rows.

Each item keeps `selectionId`, `caseId`, optional `subtitle`, and `inputs`.
`selectionId` identifies one Case activation, while `caseId` references a reusable
definition. A Suite can reference one Case several times with different inputs,
or several different Cases. Case definitions do not declare implicit executions.
The source-validation filter remains `selectionIds`; do not rename it to `suiteIds`.
Internal `FlowSuite.Selection`, compiled plans, history and checkpoint formats
retain their existing names. Equivalent source spellings and group-only changes
have the same semantic compiled plan and plan hash; raw source hashes still
identify the original bytes. Diagnostics use the authored coordinate
(`suite[0].inputs`, `suite.items[0].inputs`, or `selection[0].inputs`).

## Run Case Finally only on the last selected item

`suite.skipIntermediateFinally` is an optional boolean. **Omitted means `false`**.
With either spelling, each started item follows its own Case Finally. The array
forms of `suite` and `selection` use this default. To opt in, set the field on the
`suite` object alongside `items`. This JSON fragment reuses the shipping example:

```json
{
  "suite": {
    "skipIntermediateFinally": true,
    "items": [
      { "selectionId": "shipping/below", "caseId": "shipping-fee", "inputs": { "subtotal": 9999, "expectedFee": 800 } },
      { "selectionId": "shipping/threshold", "caseId": "shipping-fee", "inputs": { "subtotal": 10000, "expectedFee": 0 } }
    ]
  }
}
```

With both items selected, `shipping/below` skips its Finally and
`shipping/threshold` runs its own. Selecting either item alone runs its Finally.
The executor uses the frozen selection order. Step cleanup, framework resource
release, evidence and reporting still apply to each started item. Put work required
between successful items in their Normal path. The Suite does not change Editor mode.

Before enabling this policy, identify resources an item acquires in one Step and
still owns in later Steps. A failed assertion or timeout can skip the remaining
Normal steps, including a restore action at the end. Each such resource needs a
release path that can run under the original item's ownership and verify restoration
before the next item uses it. If a resource relies on Case Finally for release,
keep `skipIntermediateFinally` at its default of `false`.

An intermediate item that fails or times out skips its business Finally. The
executor records the outcome and can continue under the usual resource and
safety checks. Explicit top-level `continueOnCaseFailure: false` stops the Suite
after a started item fails. If an item is individually refused before startup,
the executor logs the reason, marks that item failed with `startCommitted=false`,
and tries the following item. If the last selected item cannot start, the Suite
ends without a business Finally. It never returns to an earlier item for cleanup.
A Suite cancellation or executor-wide failure ends further dispatch.

In Case reports, check `cleanup.businessFinallyOutcome`: an intermediate item
records `SkippedBySuitePolicy`. Check the final item's own result and framework
release independently.

## Separate definitions from suite membership

`caseDefinitions` declares reusable Cases, including their input schemas,
Normal/Finally trees and assertions. `suite` declares the actual suite members:
each item has a unique `selectionId`, a defined `caseId`, and an `inputs` object.
One Case can occur multiple times with different inputs. Defining a Case alone does
not select it for execution.

Use the complete [JSON suite](../assets/flow-authoring/shipping-suite.flow.json) or
its equivalent [native YAML suite](../assets/flow-authoring/shipping-suite.flow.yaml).
Both reuse the two [shipping Steps](../assets/flow-authoring/ShippingFlowSteps.cs.txt):
`example.shipping.quote` and `example.shipping.assert_fee`. The Steps and cases are
teaching resources, not automatically installed or registered project capabilities.
Inspect the compiled Step catalog and reuse approved project Steps first. For real
shipping acceptance, the quote must call the project's actual business implementation.

The plan contains two definitions and three selected occurrences:

| Selection ID | Case ID | Purpose |
| --- | --- | --- |
| `shipping/below` | `shipping-fee` | Quote 9999; independently expect fee 800 |
| `shipping/threshold` | `shipping-fee` | Quote 10000; independently expect fee 0 |
| `shipping/boundary-pair` | `shipping-boundary` | Check both sides of the threshold within one scenario |

`shipping-fee` has one quote/assert pair and receives `subtotal` and `expectedFee`.
Its two selections share exactly the same business procedure. `shipping-boundary`
has two quote/assert pairs and receives `belowSubtotal`, `belowExpectedFee`,
`atSubtotal` and `atExpectedFee`. Its test goal and control tree cover the pair as
one scenario. Merely changing input values would not justify duplicating a Case.

The boundary Case deliberately overlaps the two individual checks to demonstrate
composition and diagnosis. Keep or remove that overlap according to the real
coverage goal. Do not duplicate scenarios merely to increase the Case count.

## Choose stable identities and independent members

Keep `caseId` unique among definitions and `selectionId` unique among selected
occurrences. Use descriptive, stable IDs so filtering, reports and source references
remain understandable. `nodeId` is globally unique across every definition in the
plan, including both Normal and Finally trees. The example prefixes nodes with
`fee-` or `boundary-`; copying a Case without renaming its nodes is invalid.

Each Selection merges its `inputs` over its Case's `parameterDefaults` and validates
the complete result against `parametersSchema`. Assertions compare actual outputs
with independent expected inputs. The example only uses `currentCase` output
bindings from an earlier quote to its corresponding assertion; no member depends
on another member's outputs or successful execution.

Give every Case its own explicit preconditions and owned cleanup. Resource-owning
Steps need the public phased lifecycle and resource ownership contract, and the
Case's Finally must describe required business restoration. Do not assume the
previous Case prepared the next Case's state, or that grouping supplies implicit
Suite setup/teardown, inheritance or automatic retries. The teaching quote/assert
Steps acquire no resources, so both Finally sequences are explicitly empty.

The framework has explicit `fixtureGroups` for supported shared-fixture scenarios;
those require their own ownership, ordered membership, policy and budget contracts.
Do not replace that contract with mutable static fields or a client-owned fixture.
See [the existing fixture/client contract](flow.md) and the current authoring API
before introducing this advanced feature. The teaching suite needs no fixture group.

## Select smoke and regression scope explicitly

Save the desired plan under the configured Flow Runner root, such as
`Assets/FlowCases/shipping-suite.flow.json`; the default root is `Assets`.
Use `.flow.json` or `.flow.yaml`, then request a manual scan. Scanning discovers
sources; source validation and execution remain separate operations.

A small smoke plan may select only `shipping/threshold`; a regression plan may
select all three occurrences. Use purpose-specific complete files when that makes
ownership clearer, or pass explicit `selectionIds` to the source validator. Native
v2 has no arbitrary `tags` field. Use `suite.group` for Runner organization only;
it does not select a subset of the Suite or replace explicitly chosen `selectionIds`.

For example, validate this source and choose two members:

```json
{
  "request": {
    "sourceFormat": "json",
    "sourcePath": "Assets/FlowCases/shipping-suite.flow.json",
    "selectionIds": ["shipping/threshold", "shipping/boundary-pair"]
  }
}
```

This is the request to the discovered `unity_flow_validate` tool, not a run request.
Supply exactly one of `sourcePath` or `sourceText`. For the equivalent native YAML
source, use `sourceFormat: "yaml"` and its `.flow.yaml` path.

| `selectionIds` | Native source-validator behavior |
| --- | --- |
| Omitted or `null` | Keep all authored selections in document order |
| Nonempty array | Keep the named selections in the supplied array order |
| `[]` | Reject with `FLOW_SELECTION_EMPTY` |
| Blank or repeated ID | Reject with `FLOW_SELECTION_INVALID` |
| Unknown ID | Reject with `FLOW_SELECTION_NOT_FOUND` |

`caseDefinitions` order does not schedule members; the resulting `suite` order
does. This filter is a source-validation request field, not a native plan root field.
If using it for a run, submit the returned validated authored snapshot, rather than
accidentally submitting the original unfiltered source. All authored Case definitions
remain in the filtered plan and must still be valid, including their node IDs.
With explicit fixture/source groups,
the projected plan must still satisfy their membership and contiguous-order rules;
an arbitrary reordering can be rejected. Do not silently drop or repair those rules.

## Budget the whole selected suite

`budget.totalMs` must cover the compiler's complete worst-case estimate, including
each selected occurrence's control work, Action cleanup, Case evidence and dispatch,
plus Suite reporting and any declared fixture reserves. Increasing the number of
selections increases the required budget even when they reuse one Case definition.

For a new plan, add the Normal timeout and framework cleanup/evidence budget for
every selected item. Add the business Finally timeout for every item that runs
Finally. With `skipIntermediateFinally: true`, only the last selected item adds
this timeout, including a single-item selection. Earlier items share their framework
reserve between outstanding cleanup and reporting. Add Suite reporting and any fixture reserves. With automatic
Case timeout, dispatch is already included in Normal worst-case time; do not add it twice.
For example, with two 1000+1000 ms Actions, automatic Case timeout, 60000 ms dispatch,
5000 ms Finally and 15000 ms reporting, one selection without fixtures reserves
(4000 + 60000) + 5000 + 15000 + 15000 = 99000 ms. These are illustrative inputs,
not universal defaults. Legacy snapshots retain their original reserves on restore.

The teaching plan declares `totalMs: 500000`. This is a finite cap, not a prediction
of elapsed test time. Let the official compiler calculate and verify the current
complete budget; an undersized plan fails with `FLOW_BUDGET_TOO_SMALL`.

The example explicitly sets `continueOnCaseFailure: true`, also the default when
omitted in a new authored plan. Use this for ordinary independent Cases to collect
multiple failures in one Suite. Set it explicitly to `false` only when later Cases
must not run after an earlier failure. The `true` policy permits only the
framework's supported continuation cases, such as a reported business failure with
verified cleanup/evidence/report and no safety fault. A supported execution policy
can additionally admit bounded failure/timeout continuation under its own checks.
It does not authorize ignoring cleanup faults, failed finalization, compilation,
cancellation or service invalidation. Later success never erases an earlier failed
member from the Suite result. Preserve original per-member and aggregate outcomes.

## Validate once as a whole and submit once

After the required Steps are compiled and registered, validate the complete selected
plan. The source validator checks syntax and definitions, resolves selected Case
defaults/inputs, validates Step schemas and runs pure business-parameter checks for
values already known. Output-bound arguments remain deferred until the executor
checks actual merged inputs before their consumers run. A business assertion mismatch
is execution failure, not malformed JSON/YAML or invalid input syntax.

Inspect `ok`, `argumentsComplete`, deferred checks, source diagnostics, execution
support and the returned authored snapshot/hash. Resolve failures before submission.
A successful preflight does not reserve an executor or prove fresh runtime admission.

For an authorized run, follow [the shared execution contract](automation-steps.md):
submit the complete frozen plan once through the official Operation entry, observe
the original operation/Suite/Case identities, and retain the original fixed budgets.
The sole executor owns ordering, cancellation, Finally, resource release and reports.
Do not build a client loop that starts each Selection separately, retry failed members
automatically, or call Step callbacks directly.

Report the selected scope, Suite outcome, each member's business outcome, Finally/
cleanup status, evidence/report status and any skipped or unverified work. A displayed
file or successful import is not business acceptance; a submission receipt alone is
not a completed run. Check per-member reports when the Suite stops early.

## Keep other authoring routes on the same model

Cross-file composition must freeze the exact chosen sources and data into one
complete plan, preserve their source receipts and accepted order, resolve identity
collisions, and compile/submit once. Use the supported aggregate importer for concise
YAML; it is a distinct input grammar, not permission to concatenate arbitrary native
documents or execute a file loop. Inspect returned Case/Selection IDs rather than
guessing importer prefixes. See [YAML authoring](flow-yaml-authoring.md).

A pure C# builder can compose these same definitions and selections and expose one
complete native v2 JSON document through `[FlowPlanSource]`. It still requires the
same validation, budget and official execution path. The builder constructs data;
it must not perform business setup, execute Steps or launch runs. See
[C# plan sources](flow-csharp-authoring.md). NUnit `[Test]`/`[TestCase]` are not
required to define, discover or execute this FlowSuite.
