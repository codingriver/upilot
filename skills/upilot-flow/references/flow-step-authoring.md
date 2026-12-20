# Designing a business FlowStep

Use this guide when the compiled built-in and approved project Step catalog cannot
express the required business action or assertion. Read [the execution
contract](automation-steps.md) and [case authoring policy](flow.md) first. New case
orchestration prefers JSON, then YAML, then C# plan construction; a new C# business
Step does not change that order.

## Design from the observable business contract

Declare focus requirements from the actual input path in `FlowStepMetadata.focus`:
the OS foreground, Unity view and receiver layers, finite recovery limit, safe replay
policy and any provider/argument-dependent behavior. Empty metadata means unknown.
Built-in catalog policies come from `FlowFocusPolicies`; regenerate the
[focus matrix](flow-focus-matrix.md) after changing them. The optional
`upilot.ensure_focus` is documented in [Case authoring](flow-case-authoring.md).
It does not replace consumer checks. Reuse `UPilotFocusController` and
`FlowFocusBudget` inside the original committed phase; never call a focus Step's
`Execute`, add a scheduler, reset the Case receiver budget or weaken a driver's
required layers. Keep input replay in the original action after verifying effects.

1. State the business behavior and independent expected result. Identify normal,
   boundary and invalid-input cases before choosing UI or implementation details.
2. Inspect the compiled Step catalog and existing project cases. Reuse registered
   capabilities, including assertions, rather than adding a Step per test case.
3. Add only the missing action, observation or assertion. Define a stable project ID,
   parameter types, defaults, bounds, output types and permitted Editor modes. Keep
   case data and sequencing in the case source.
4. Identify any resources the Step actually owns and its required cleanup. Business
   effects belong in executor-authorized callbacks; the executor owns sequencing,
   budgets, cancellation, Finally and reports. Do not implement a private runner.

For new JSON/object Steps, inherit `FlowObjectStepBase` and read the
[object context contract](flow-object-context.md). It prepares one effective
`FlowStepContext.Arguments` view per occurrence and shares Case state through the
existing executor. `FlowJsonStepBase` remains the compatible string adapter used
by the teaching example below. Both supply schema-driven metadata. Use `FlowReadOnlyStepBase` or
`FlowPhasedStepBase` when their lifecycle contract fits the required implementation;
consult their actual public API before choosing. The JSON adapter advertises
recovery as unsupported and does not supply business recovery across Domain Reload.

## Design reusable parameters and compatible extensions

Design a Step around a cohesive reusable business capability. When scenarios share
the same business semantics and execution mechanism but differ in input data, target
objects, operation options or assertion conditions, prefer typed parameters, deliberate
defaults and explicit optional configuration over creating a Step for each small
variation. Keep scenario data and sequencing in FlowCase.

When extending an existing Step, preserve established parameter meanings and default
behavior so existing cases continue to work without edits. Prefer optional additions
with compatible defaults; treat an unavoidable breaking change as an explicit contract
change and identify affected callers rather than silently changing their behavior.
Declare types, bounds, supported choices and valid combinations in the schema and
pure parameter checks.

Keep parameterization within the Step's business responsibility. Avoid unrelated
switches, arbitrary scripts or a generic dispatch mechanism that hides different
business workflows. Split capabilities when their business responsibilities or
lifecycle/resource ownership contracts materially differ; use FlowCase to compose
them. Check representative existing callers and meaningful parameter variants when
validating an extension.

## Choose a public capability before adding a Step

| Need | Use | Boundary |
| --- | --- | --- |
| Check several fields of one published output | Native JSON/YAML `kind: AssertFields`, or `FlowPlanBuilder.AssertFields` | Source preparation expands it to an ordered `Sequence` of `upilot.assert_output.<type>` Actions. There is no batch assertion Step. |
| Call a known synchronous static method with test data | `upilot.method_call` | Fix `typeName`, `methodName` and `parameterTypeNames` in `arguments`. Bind **all** `parameters` from a Case input or a previous array output, or supply the literal list. There is no per-element merge. |
| Count events or sample distinct frames in a business Step | `FlowSampleWindow<T>` | `RecordEvent` counts every call; `TryRecordFrame` ignores repeated/older frame IDs. The caller owns the clock, subscription and release. It is not a monitoring Step. |
| Compare a known set of files before and after an action | `FlowFileSet.Capture` and `Diff` | Pass an authorized directory and explicit relative names. Compare raw bytes, not timestamps. This does not discover unlisted files, grant deletion rights or replace workspace cleanup. |

For example, instead of two Actions each binding `actual` to a field of `read`,
write the producer once (native YAML shown; native JSON uses the same keys):

```yaml
- kind: AssertFields
  nodeId: check
  from: read
  timeoutMs: 10000
  cleanupTimeoutMs: 5000
  fields:
    - {path: /count, type: integer, expected: {input: {name: target}}}
    - {path: /ready, type: boolean, expected: true}
```

With `target` declared as an integer Case input, this yields `check/count` and
`check/ready`. Under normal stop-on-failure behavior the second is skipped, not passed, if the first fails. Set a
field's `nodeId` to preserve a prior report ID or distinguish repeated paths.
Timeouts apply **per Action**; retain the original occurrence budgets. Submit the
prepared `authoredPlanJson` from `unity_flow_validate`, not the shorthand, for
Operation validation and execution.

For `method_call`, array arguments and bindings are independent: e.g. signature
`["System.String", "System.Int32[]"]` accepts `parameters: ["sample", [1, 2]]`.
To vary the whole list, put `parameters: {input: {name: argv}}` under `bindings`
and declare `argv` as an array. Use `[]` for no arguments. Supported parameter
types are Boolean, Int32, Int64, Single, Double, String and their one-dimensional
arrays. The method must be public, static and synchronous. Return values also
support `System.String[]`. Existing consumers can read `/value` and `/returnType`.
For a typed binding, use `/stringValue` for a non-null string or
`/stringArrayValue` for a non-null string array without null entries (including
an empty array). Other arrays and direct array comparisons with `expected`, `op`
or `tolerance` are unsupported. Check the receiving Step's size and item limits.

## Find framework helper APIs in source

Resolve the current project's installed `io.github.codingriver.upilot` package root.
Directory paths below are package-relative; bare script filenames are relative to
`Editor/Flow/Editor/Authoring/`.
Read only the files relevant to the task and reuse the applicable authoring APIs.

| Purpose | Source scripts |
| --- | --- |
| Public helpers; discover C# scripts recursively as needed | `Editor/Flow/Helper/` |
| Scoped C# fixture factories and owned handles (`UPilot.Flow.Editor`) | `Editor/Flow/Helper/Fixtures/`; see [fixture helpers](flow-fixture-helpers.md) |
| Declare parameter schemas, read typed arguments and perform pure checks | `FlowArgumentSchema.cs`, `FlowArgumentReader.cs`, `FlowArgumentChecks.cs` |
| Use prepared arguments, Case state and immutable JSON values | `FlowObjectStepBase.cs`, `FlowObjectContext.cs`, `FlowJsonValue.cs` |
| Inherit the JSON Step adapter, parameter checks and output helpers | `FlowJsonStepBase.cs` |
| Inherit result, context, checkpoint, shared-value and output helpers | `FlowStepBase.cs` |
| Inherit phase, resource and artifact proposal/observation helpers | `FlowPhasedStepBase.cs` |
| Choose a pure-observation or resource-intent base | `FlowReadOnlyStepBase.cs`, `FlowResourceStepBase.cs` |
| Construct and compare typed values | `FlowValueComparer.cs` (also defines `FlowValue`) |
| Record bounded observations or compare named file sets in C# | `FlowSampleWindow.cs`, `FlowFileSet.cs` |
| Convert Unity numeric components to finite evidence values | `FlowEvidenceValues.cs` |
| Access definition services and native YAML preparation | `FlowAuthoringServices.cs` |

`Editor/Flow/Helper/` is the public static helper API directory. Public static methods
on publicly accessible types are reusable entry points. Fixture factories also return
scoped public instance APIs; resolve the nearest assembly reference. Query the
current directory and its subdirectories when needed so new scripts are included
without maintaining a method list. An empty directory supplies no helper methods.

Inspect both public APIs and protected helpers available through the chosen base,
including inherited members. Read signatures, implementation and necessary delegated
interfaces/implementations before use. Definition and YAML service methods are declared
in `Editor/Flow/Contracts/IFlowDefinitionServices.cs` and
`Editor/Flow/Contracts/IFlowYamlPlanImportService.cs`, relative to the same package root.
Use the installed version's actual API; report unavailable source rather than guessing
method names or substituting another package version.

Follow [the execution contract](automation-steps.md) for pure validation, committed
phases, main-thread writes, ownership, verified resource results and retired entrypoints.
Visibility or an old comment alone does not establish that a method is supported in
the current lifecycle; a static helper is not necessarily free of execution effects.
This index routes API discovery; method details stay in source.

## One teaching scenario across all formats

The [shared authoring assets](../assets/flow-authoring/) use shipping fees in **integer
minor currency units**, not floating-point major currency values. The complete
[ShippingFlowSteps.cs.txt](../assets/flow-authoring/ShippingFlowSteps.cs.txt) contains
two project Step implementations. It is an inert source example rather than an
automatically installed or discovered project script.

| Step | Static arguments | Output / result |
| --- | --- | --- |
| `example.shipping.quote` | `subtotal`: integer >= 0, required; `baseFee`: integer >= 0, default 800; `freeFrom`: integer >= 1, default 10000 | Integer `fee` >= 0 |
| `example.shipping.assert_fee` | `actual` and `expected`: integers >= 0, both required | Succeeds when equal; otherwise `EXAMPLE_SHIPPING_FEE_MISMATCH` |

The teaching quote formula is `subtotal >= freeFrom ? 0 : baseFee`. Its illustrative
rate policy additionally requires `baseFee <= freeFrom`. These rules describe the
example, not a universal shipping policy. Replace the formula with the project's
real business API when adapting the Step. Expected values belong in independently
chosen test data; do not compute them using the same formula under test.

The assertion Step illustrates a stable business failure code. Reuse an existing
appropriate numeric assertion Step in a real project when the catalog provides one.
Neither teaching Step acquires a transient resource, so the inherited default
`OwnsTransientResource=false` applies and an empty Case Finally is appropriate. Do not
invent cleanup actions for resources these Steps never acquire.

## Declare schema and pure parameter checks

`Arguments` returns a `FlowArgumentSchema`; `Outputs` declares published output
fields. For example, the quote Step declares:

```csharp
protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
    .Integer("subtotal", min: 0, required: true)
    .Integer("baseFee", defaultValue: 800, min: 0)
    .Integer("freeFrom", defaultValue: 10000, min: 1);

protected override FlowArgumentSchema Outputs => new FlowArgumentSchema()
    .Integer("fee", min: 0, required: true);

protected override void ValidateArguments(FlowArgumentReader arguments)
{
    RequireArgument(arguments.Integer("baseFee") <= arguments.Integer("freeFrom"),
        "baseFee", "EXAMPLE_SHIPPING_RATE_INVALID",
        "baseFee must not exceed freeFrom in this teaching rate policy.");
}
```

Schema checks types, required fields, ranges, lengths, choices and array constraints.
Unknown fields are rejected by the generated object schema. Integer parameters use
strict Int64 tokens; strings, fractional or exponent-form numeric tokens do not become
integers. Defaults apply when a field is missing, not when it is explicitly null.
The reader does not coerce types or materialize defaults into `ToJson()`.

In `FlowJsonStepBase`, **required fields must exist in static Action `arguments`**,
even if a binding will override them. Supply a schema-valid static value for `subtotal`
or `actual` in each Action; put varying values in Case inputs or Step output bindings.
Resolved inputs override same-named arguments. A required value supplied only by a
binding fails the static argument contract. Do not change a field to optional merely
to hide that error. The standalone `FlowArgumentReader.Merge` API has a broader merge
contract; it does not change the adapter's static-required rule.

Use `ValidateArguments` only for pure relationships among effective parameter values.
It may run repeatedly during validation and before execution. Do not read business
services, change scenes, create fixtures, acquire resources or execute test assertions
there. In particular, `actual == expected` is the assertion Step's business result;
it belongs in `Begin`, not `ValidateArguments`. Valid but unequal values must pass
parameter validation and fail only when that assertion actually runs.

Common protected helpers and their independent public equivalents are:

| `FlowJsonStepBase` helper | `FlowArgumentChecks` equivalent | Purpose |
| --- | --- | --- |
| `RequireArgument` | `Require` | Pure relationship with field, stable code and message |
| `RequireNotBlank` | `NotBlank` | Non-whitespace text |
| `RequireRange` | `InRange` | Inclusive integer or finite-number range |
| `RequireOneOf` | `OneOf` | Allowed values |
| `RequireUnique` | `Unique` | Duplicate rejection |

Failures throw `FlowArgumentValidationException`, preserving `Code` and `FieldPath`.
Use those helpers instead of copying parsing, schema or diagnostic code into each
Step. Ordinary business failure uses `FlowStepException` with a nonblank stable code.

## Understand validation and execution separately

| Boundary | What it checks | What it does not establish |
| --- | --- | --- |
| Source syntax | Strict JSON or the selected YAML grammar | Valid Step IDs, parameters or business behavior |
| Flow definition | Case/Selection IDs, references, bindings, scopes, schema compatibility and budgets | Fresh Editor admission or business success |
| Argument schema | Effective known argument types, required fields and declared constraints | Unknown future producer output values |
| Pure argument business checks | `ValidateArguments` with known effective values | The action's business result |
| Runtime resolved arguments | The actual bound values before preparing the current Step's resources and business execution | Success of the subsequent action/assertion |
| Execution admission | Fresh authoritative Editor facts, current permission/capability and the sole executor slot | The test's eventual outcome |

For Case parameters, selection `inputs` override `parameterDefaults`. At the Step
boundary, resolved bindings override same-named static `arguments`; declared reader
defaults supply only missing optional fields. Bindings carry typed values, not JSON
text disguised as strings.

When `actual` comes from the quote Step's future `fee` output, static validation checks
the producer, scope and declared integer type. It cannot assert the future fee. The
result identifies `deferredChecks` and reports `argumentsComplete=false` while the
unresolved override remains. The JSON adapter defers the entire custom cross-field
check for that Action rather than applying it to a static fallback value. Known source
arguments still must satisfy their schema.

The original executor resolves the actual producer output and checks effective
arguments before the current Step prepares resources or enters business execution.
The adapter defensively checks again before proposing its begin phase. Do not depend
on an exact validation-call count. Successful static validation, complete arguments,
execution capability and current admission are distinct results; all precede an
authoritative business result.

## Execute and report the business result

Implement business work in `Begin(FlowCommittedPhase phase, FlowArgumentReader
arguments)`. The example quote publishes `Output(phase, "fee", fee)` and calls
`Succeed()`. Output declaration/schema checks and publication remain in the base and
executor. The assertion compares its effective `actual` and `expected`, throws
`FlowStepException("EXAMPLE_SHIPPING_FEE_MISMATCH", ...)` on mismatch, and otherwise
calls `Succeed()`. The adapter preserves that failure code and logs the original
exception through its default reporting path.

Do not call a Step's Execute/Begin method from case builders, NUnit wrappers, MCP
client scripts or another Step. Use the complete plan and the official validation,
single Start and original-run observation workflow in [automation-steps.md](automation-steps.md).

## File evidence and cross-window transfer

`upilot.file_fingerprint` reads one ordinary file without importing it. For a Case workspace, bind the current `workspace_create` output `/workspaceId` and give a manifest-relative `path` declared in `files` or `ownedPaths`. For an ordinary project asset, use `scope: asset`, an explicit `Assets/...` path and no workspace ID. A required file is the default. The outputs `exists`, `size` (bytes) and `sha256` can be bound to the existing assertion Steps. Missing with `allowMissing: true` is `false, -1, ""`; an existing empty file has a real SHA-256. The limit is 64 MiB, input is raw bytes, and locks, nonregular paths and unstable reads fail. Two equal samples prove equal bytes at the two observation points only.

`upilot.editor_drag_drop` sends an Editor-local gesture between two **already open, different** windows in EditMode. For each of `source` and `target`, specify one of `fixtureHost: true`, an input-registry `inputHandle`, or a unique exact `windowType`, plus one of `elementName` or a content-local `point: {x, y}`. Provide `payload: {kind: asset, assetPaths: [...]}` or `{kind: gameobject, gameObjectIds: [...]}`. IDs are strings; order matters. Bind complete endpoint/payload objects when the fixture supplies them. `expect: performed` requires one matched target update and perform; `notAccepted` requires an observed update, `None`/`Rejected`, and zero performs. Bind `outcome`, `updatedReceived`, `performCount`, `visualMode`, or `payloadCount`. Verify the actual document or receiver in a separate assertion. Frozen endpoints, stale handles, ambiguous hits and a missing target receipt cannot yield a pass. A dispatched edge is never replayed. The caller does not accept on behalf of the receiver or enter the physical OS drag loop. Use `upilot.flow.ui.drag` for a pointer gesture within a single window.

Package-owned examples include `Tests~/UPilot.Tests/Tests/Flow/Cases/Core/file-fingerprint.flow.json` and the cross-window drag cases in `Tests~/UPilot.Tests/Tests/Flow/Suites/UIToolkit/UIToolkit-Editor.flow.json`. The cross-window cases include failure and cleanup checks.

## Review the designed cases

Use independently specified expected fees for subtotals below, exactly at and above
the threshold. Include a valid nondefault policy and invalid `baseFee > freeFrom`.
Add malformed/type/range/unknown-field inputs when checking validation behavior.
An intentionally wrong but schema-valid `expected` tests the assertion's runtime
failure code; it is not a parameter-validation negative case.

The same registered Steps and expected data should drive the JSON, native YAML and
C# plan examples in the shared assets. A successful schema/parameter validation is
not evidence that the example C# compiled or that its business test executed. Verify
changed project C# through the authorized Unity compile workflow, then validate and
run only the applicable authorized cases; report unexecuted coverage explicitly.

## Real-time controls and expensive observation

A persisted Flow Poll interval is an observation schedule, not a guaranteed game-frame
clock. Do not use it to steer movement, stop at an exact position or drive a control
loop that must run every frame. Prefer one committed request to the normal business
controller, which owns its navigation and stopping. When frame-level evidence is
required, install one Step-owned observer in the committed phase, sample read-only
on the native frame loop, and remove it in owned cleanup. Keep input ownership and
release assertions; never move a Transform directly to make a navigation test pass.

Use only scenario-relevant diagnostic categories and preserve the prior settings
for verified restoration. Preserve Error/Exception visibility and required business
evidence. Avoid repeated success/polling logs and optional verbose stacks where the
scenario does not need them; do not suppress failures or globally change logging.
Choose timeouts from the business contract and measured worst cases, with allowance
for cleanup and persistence. Do not turn inflated timeout totals into performance
claims or enlarge a deadline after an operation starts.
