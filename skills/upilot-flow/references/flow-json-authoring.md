# Author Flow cases in JSON

For native conditional/loop syntax and complete examples, use
[control-flow authoring](flow-control-flow-authoring.md). Execution/log/error
policies and shared fixture definitions are covered in
[policies and fixtures](flow-policies-fixtures.md). Keep these extensions inside
the same compiled plan and executor contract.

Read [the shared Flow contract](automation-steps.md) first. Prefer JSON for new
case orchestration, YAML next, and a C# plan source when programmatic construction
is useful. Respect an explicit user choice or established project convention.
This guide uses native FlowPlan v2; it does not create a second runner.

For scenario boundaries, parameter design and owned cleanup, use
[Case design](flow-case-authoring.md). For multiple Cases, Suite grouping and one
complete selected plan, use [Suite composition](flow-suite-authoring.md) and its
[complete JSON example](../assets/flow-authoring/shipping-suite.flow.json).

## Start from the complete teaching plan

Use [shipping.flow.json](../assets/flow-authoring/shipping.flow.json), paired with
the complete [shipping Steps](../assets/flow-authoring/ShippingFlowSteps.cs.txt).
These are teaching resources, not automatically registered project capabilities.
Inspect the compiled Step catalog first and reuse approved business Steps when
they already provide the needed action and assertion. Only implement missing
capabilities; follow [Step authoring](flow-step-authoring.md) for that work.

To try this particular example deliberately, add the teaching Steps to the project's
Editor assembly, obtain a verified Unity compile, and confirm these registered IDs:

| Step ID | Contract |
| --- | --- |
| `example.shipping.quote` | Quote a fee from nonnegative `subtotal` and `baseFee`, positive `freeFrom`; output integer `fee` |
| `example.shipping.assert_fee` | Assert nonnegative integer `actual` equals independent test-data `expected` |

The quote implements the teaching rule `subtotal >= freeFrom ? 0 : baseFee` and
requires `baseFee <= freeFrom`. Real business coverage must call the project's actual
shipping API. Keep expected results independent of that implementation.

Copy the complete plan to `Assets/FlowCases/shipping.flow.json`, or another path
under the configured Flow Runner case root. The default root is `Assets`.
Use the exact lowercase suffix `.flow.json`; plain `.json` is not a discovered case.
Installing a Skill does not copy these files into `Assets` or compile their Steps.

Require unique property names in every JSON object, including each nested action,
argument and binding. Check the raw source before converting to a dictionary,
since some parsers silently keep the last value. After a file move or addition,
follow [Flow Runner source changes](flow.md#flow-runner-source-changes).

## Define a Case once and select its inputs

The document has `format: "upilot.flow"`, `schemaVersion: 2`, a total budget,
`caseDefinitions`, and `suite`. A Case owns reusable Normal/Finally control
trees. Each Selection names that Case and supplies one concrete input set:

| Selection ID | Case ID | `subtotal` | `expectedFee` |
| --- | --- | ---: | ---: |
| `shipping/below` | `shipping-fee` | 9999 | 800 |
| `shipping/threshold` | `shipping-fee` | 10000 | 0 |

These two `suite[].inputs` objects are the example's two data sets. Native v2
does not accept `dataRows`, `rowId` or `rowIds` on these definitions/selections.
Use stable unique Case/Selection IDs; node IDs must be unique across all definitions.

`parametersSchema` declares the Case inputs. Here both fields are required integers
with `minimum: 0`, and unknown properties are rejected. `parameterDefaults` may be
partial; each Selection's inputs override the defaults and must form a valid complete
parameter object. Do not assume arbitrary JSON Schema keywords are supported:
use the framework's documented subset and installed authoring API.

The Normal sequence calls `quote` and then `assert-fee`. The expected fee comes
from test data, while the actual fee comes from the earlier Step's declared output.
Neither teaching Step acquires a resource, so its Finally sequence is empty.
Real resource-owning Cases must provide the corresponding owned cleanup.

The sample uses `timeoutMs: 1000` and `cleanupTimeoutMs: 1000` on each Action, and
`budget.totalMs: 500000`. Total budget must cover every selected Case's worst-case
control work, cleanup, dispatch and evidence plus suite reporting; it is not merely
the sum of Action timeouts. Let the official compiler verify the complete budget.

## Keep static arguments and bindings explicit

Every Action names a registered `stepId`, an explicit `arguments` value, and optional
`bindings`. A binding has exactly one of `literal`, `input`, or `output`:

```json
{
  "actual": {
    "output": { "nodeId": "quote", "scope": "currentCase", "path": "/fee" }
  },
  "expected": { "input": { "name": "expectedFee" } }
}
```

This is the assertion Action's bindings object. Input names must be declared in
the Case parameter schema. An output binding needs a preceding producer whose
declared output schema contains the JSON pointer; here `quote` declares `/fee`.
The producer must dominate its consumer in the control tree.

For `FlowJsonStepBase`, static `arguments` must already satisfy the Step schema's
required fields. The quote therefore contains `subtotal: 0`; the assertion contains
`actual: 0, expected: 0`. Resolved bindings override these values. A future binding
does not excuse a missing or invalid required static argument.

Case inputs and literals are known during preflight, so the framework checks their
effective parameters and calls the Step's pure `ValidateArguments` method. A future
output is unknown: the framework reports a deferred check, skips cross-field rules
that would depend on its temporary fallback, and validates the actual merged
parameters before the consumer executes. An assertion mismatch is a business
execution failure, not invalid test syntax or an invalid parameter combination.

## Validate before running

Discover the current semantic MCP tools, then call `unity_flow_validate`:

```json
{
  "request": {
    "sourceFormat": "json",
    "sourcePath": "Assets/FlowCases/shipping.flow.json"
  }
}
```

Supply exactly one of `sourcePath` or `sourceText`. File sources must remain within
the confirmed Unity project's `Assets` or `Packages`. To check only the first
Selection, add `"selectionIds": ["shipping/below"]` inside `request`.
Omitting `selectionIds` or using null selects all authored Selections; explicit
`[]` and missing IDs fail. Do not send old row-selection fields.

The public C# equivalent is `await FlowExecutionService.ValidateFlowSourceAsync(
new FlowSourceValidationRequest { sourceFormat = "json", sourcePath = path })`.
Enter on Unity's main thread and await it; Agent Editor work should prefer the
semantic MCP tool. Source validation never starts a run: `started` remains false.

Read the returned `upilot.flow.validation/1` result and its diagnostics:

| Result | Meaning |
| --- | --- |
| `ok` | Syntax, definitions and all currently decidable parameter checks passed |
| `argumentsComplete` | No argument checks remain deferred; false can be normal with output bindings |
| `deferredChecks` | Parameter checks requiring values produced during execution |
| `executionSupported`, `executionRejectionCode` | Execution capability assessment; not a reserved slot or successful admission |
| `diagnostics` | Severity, stage, code, path, Case/Selection/node/Step identity and source coordinates when available |
| `authoredPlanJson`, `planHash`, `hashFormat` | Validated authored snapshot and its identity for the existing execution contract |

Stages distinguish `syntax`, `definition`, `argumentSchema` and `argumentBusiness`;
source-reading failures may have stage `source`. Check machine codes and paths
instead of treating every failure as malformed JSON. Zero line/column means no
coordinate is available; do not invent one. A successful validation does not prove
current admission, business success, cleanup or report completion.

## Diagnose an intentionally invalid parameter

[shipping-invalid.flow.json](../assets/flow-authoring/shipping-invalid.flow.json)
is the complete plan with only the quote's static `baseFee` changed to `-1`.
Save it separately and validate it with its own source path. With the teaching Steps
compiled, the expected rejection is:

```text
ok = false
started = false
stage = argumentSchema
code = FLOW_ARGUMENT_SCHEMA_INVALID
path = caseDefinitions[0].normal.children[0].arguments.baseFee
```

The JSON syntax is valid; `baseFee` violates the Step's nonnegative numeric schema.
A missing Step produces a different definition diagnostic, so confirm registration
before assessing this negative example. To exercise a pure business-parameter rule
instead, use `baseFee: 10001` and `freeFrom: 10000`: both fields satisfy their numeric
schemas, but the quote rejects their relationship with
`EXAMPLE_SHIPPING_RATE_INVALID` at stage `argumentBusiness`.

Finally, use Flow Runner's manual scan to display the file and its Case/Selection
rows. Fix errors and explicitly revalidate. When execution is requested, follow
[the shared Start/observe contract](automation-steps.md): submit the complete
validated plan once, recheck fresh admission, and observe the original identities
to a terminal outcome. Do not implement a client-side loop that runs each Selection.
