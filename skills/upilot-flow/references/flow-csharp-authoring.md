# Author Flow cases in C#

Read [automation-steps.md](automation-steps.md) for the execution contract and
[flow.md](flow.md) for client and source lifetime rules. Prefer JSON, then YAML;
choose C# plan construction when a pure parameterized builder removes meaningful
duplication or the project already has one. Implementing a business Step in C# does
not require moving its case orchestration into C#.

[Case design](flow-case-authoring.md) and [Suite composition](flow-suite-authoring.md)
also apply to C# builders: return all required `caseDefinitions` and ordered
`suite` entries in one native plan. A builder constructs data; it does not loop
over Cases to validate/start/execute them separately or create a Suite executor.

## Complete example

[ShippingFlowPlanSources.cs.txt](../assets/flow-authoring/ShippingFlowPlanSources.cs.txt)
contains the complete builder and its discoverable, parameterless wrapper. There is
no missing project helper. Its default result has the same meaning as
[shipping.flow.json](../assets/flow-authoring/shipping.flow.json) and
[shipping.flow.yaml](../assets/flow-authoring/shipping.flow.yaml): one `shipping-fee`
Case, a `quote` action, an `assert-fee` action and two selections:

| Selection | Subtotal | Expected fee |
| --- | ---: | ---: |
| `shipping/below` | 9999 | 800 |
| `shipping/threshold` | 10000 | 0 |

Amounts are integer minor currency units. The builder accepts a base fee and a
free-shipping threshold, then constructs the two boundary inputs. Those explicit
expected values express this teaching contract; real project acceptance must use
the project's actual business entry point and independently established expectations.
The matching [business Steps](../assets/flow-authoring/ShippingFlowSteps.cs.txt) are
teaching fixtures, not evidence that a project's shipping feature works.

The `.cs.txt` suffix keeps these resources inert when the Skill is installed.
For a project that needs this example, copy the Step and source files into its
appropriate Editor assembly as `.cs`, preserve the whole `UNITY_EDITOR && UPILOT`
guard and arrange that assembly's actual package references/define availability.
Compile in that project and inspect its Step/source catalogs before validation.
Reading or copying the text does not establish Unity compilation or business success.
Do not install a second copy of an already registered Step/source ID.

## Source declaration and construction

The example declares `[FlowPlanSource("example.shipping", DisplayName = "Shipping fee", BackgroundSafe = true)]`
on a public static parameterless method returning `string`. Its declaring type and
method are public and nongeneric, and the returned string is one complete native
FlowPlan v2 JSON document. IDs must be stable and unique across loaded assemblies.
The parameterized `BuildPlanJson` helper is not itself a source; the wrapper chooses
explicit parameters. Neither method executes a Step or submits a run.

Keep construction quick, synchronous and pure: no business effects, IO, waits,
resource acquisition or execution submission, including in static initializers.
`BackgroundSafe = true` explicitly permits worker-thread construction for display;
all called helpers and type initializers must support that thread. Existing declarations
default to main-thread construction. A failed worker builder is never retried on the main
thread. Read-only Unity APIs are not automatically thread-safe.

For Unity facts, set `CaptureMethod = nameof(Capture)` and give the builder exactly one
`string` parameter. Declare `public static string Capture()` on the same source type;
it runs once per source on the main thread before construction and returns an immutable
snapshot, such as a scene path or serialized plain data. The builder receives that string
unchanged. Capture must be quick, read-only and free of IO, waits and business validation;
it must not acquire resources. Never transfer a Unity object and read its properties on a
worker. Facts needed only for execution belong in the runtime Steps instead.

Capture and construction cannot be preempted by cancellation. Worker cancellation rejects
the returned result after the actual call finishes; it does not prove the worker terminated.

The complete plan still declares `parametersSchema` on the Case and concrete data
in each `suite[].inputs`. Native v2 does not take a `rowIds` field or a separate
`dataRows` table. Step `arguments` contain the required static fields; `bindings`
override those fields from Case inputs or an earlier Step's declared output.
Follow the [JSON guide](flow-json-authoring.md) for the exact binding grammar,
Normal/Finally structure, budgets and parameter-validation stages. A builder's
own argument guards do not replace the framework's source and Step validation.

## Discovery, preparation and frozen validation

Flow Runner's **扫描用例** discovers compiled `[FlowPlanSource]` declarations alongside
file cases. C# discovery uses loaded Editor assemblies; the configured file root
only restricts files. Declaration discovery itself does not invoke methods or initialize owners.
An unmarked builder is not discovered, and NUnit `[Test]`/`[TestCase]` does not make
a method a Flow source. NUnit is not required for this case authoring path.

Scan/refresh discovers metadata once on a worker and reuses that operation's discovery
for every source. It invokes each selected valid builder once: `BackgroundSafe` builders
run on a worker after optional main-thread capture; existing builders run on the main
thread. JSON parsing, Case counts, Selection rows and Step extraction run on a worker.
UI publication stays on the main thread. There is no Flow or Step-parameter/business
validation and no test execution.
Builders and owner initializers must remain quick, synchronous and free of business effects,
IO and waits; synchronous construction cannot be preempted by cancellation. Invalid signatures
and duplicate IDs are not invoked. Construction/parse failures remain visible; other sources
continue loading. Readable invalid definitions remain available for inspection.

An existing main-thread asynchronous C# integration can prepare and validate through
these public APIs; this fragment only obtains a validated snapshot:

```csharp
// Call from an existing asynchronous Unity main-thread entry point.
// Imports: System.Linq and CodingRiver.UPilot.Flow; token is its CancellationToken.
var source = FlowExecutionService.DiscoverCSharpFlowSources()
    .Single(item => item.valid && item.id == "example.shipping");
var prepared = await FlowExecutionService.PrepareCSharpFlowSourceAsync(source, token);
var validation = await FlowExecutionService.ValidatePreparedCSharpFlowSourceAsync(
    prepared, new[] { "shipping/below", "shipping/threshold" }, token);
```

Inspect `validation.ok`, `diagnostics`, `deferredChecks`, `argumentsComplete` and
`executionSupported`. `ok=true` can retain deferred output-dependent parameter
checks: the assertion's `actual` is not known until `quote` completes. A successful
static check is not a completed run. Null selection IDs mean all authored selections;
an explicit empty array or an unknown ID is an error.

For an authorized run, use that successful result's `authoredPlanJson`, `planHash`
and `hashFormat` with the ordinary official `StartFlowJson` API. Preserve the same
frozen content; do not call the builder between validation and Start. Runtime
admission still checks current permissions, authoritative Editor state and executor
availability. Observe the original operation/run IDs and inspect business, Finally,
cleanup and evidence results as described in `automation-steps.md`. Agent-driven
work uses the available semantic MCP route; a C# client cannot bypass blocked admission.

Flow Runner reuses memory/disk presentation snapshots when browsing or reopening,
including after Domain Reload; no builder runs on selection or repaint. First load without
a cache and explicit scan/refresh generate display content once per source. Legacy
declaration-only caches require explicit refresh to populate their content. Run captures and
constructs afresh on the main thread even for `BackgroundSafe` sources, validates the returned
frozen JSON and submits that same content. An attempted
Start consumes execution preparation before dispatch; uncertain Start must be observed
under its original identity, never automatically resubmitted. Display data is never an
execution receipt. See `flow.md` for snapshot and failure behavior.

## Native C# client

Use `FlowPlanBuilder.Action`, `Sequence` and `SingleCase` for a small native plan.
Use `new FlowPlanRequest(nativeJson)` for the full schema, including multiple Cases,
data selections, bindings, If, BoundedLoop, policies and fixture groups. Neither form
imports YAML. `FlowPlanBuilder.Json` serializes explicit JSON values; strings such as
`{{name}}` remain literal. Do not supply Unity objects as JSON values.

```csharp
// Inside an existing async Unity-main-thread entry; token is its CancellationToken.
var wait = FlowPlanBuilder.Action("wait", "upilot.wait_seconds",
    "{\"seconds\":0.1}", timeoutMs: 1000, cleanupTimeoutMs: 1000);
var plan = FlowPlanBuilder.SingleCase("Native client example",
    FlowPlanBuilder.Sequence("normal", wait),
    FlowPlanBuilder.Sequence("finally"), totalBudgetMs: 240000);
FlowRunResult result = await FlowPlanClient.RunAsync(plan, token);
// No second result/status schema and no eager artifact IO.
string status = result.Status;
foreach (var occurrence in result.Cases)
{
    if (!occurrence.Started) continue;
    FlowCaseEvidence evidence = await occurrence.ReadEvidenceAsync(token);
    foreach (var step in evidence.Occurrences)
    {
        var original = step.ReadSnapshot();
        if (original.outputsCommitted)
            _ = step.ReadCommittedOutputsJson();
    }
}
```

For an existing attached EditorWindow, compose UI nodes with
`FlowFixtureClient.UiAction("enter", "upilot.flow.ui.type_text", parameters, 20000)`
and submit the complete plan with `FlowFixtureClient.RunAsync(window.rootVisualElement,
plan, token)`. Supply the exact selector and driver where applicable; keyboard actions
require an explicit selector (including `:root` when intentional). Binding borrows
that exact host and releases with Detach, without closing or replacing the window.
A plan that already declares `fixtureGroups` goes directly through `FlowPlanClient`.
Official UITK invocation-lease requirements remain unchanged; use the existing
FlowNUnit continuation route when the selected provider requires it.

Native C# does not inherit the old action wrapper's `FlowRunOptions` lowering or
automatically insert screenshots/delays. Author required actions, executionPolicy,
Finally and budgets explicitly. YAML retains its existing option/import semantics.
The total budget must include actions, cleanup, fixture acquisition/release, Case
dispatch/evidence and Suite reports. Whether a cap suffices depends on the accepted timeouts
and selections, not a universal minimum for a nonempty Case. Validation rejects insufficient budgets; the client never enlarges them.

`FlowRunResult` preserves original IDs and statuses such as `SucceededWithWarnings`,
`Skipped`, `Failed`, `Canceled` and `TimedOut`; business failure returns that original
result. Validation/admission errors and unavailable or corrupted evidence still fail
explicitly. `ReadSuiteSnapshot`, Case `ReadSnapshot` and report `ReadSummarySnapshot`
return detached native DTO copies. Loop executions keep distinct Instance IDs and
loop coordinates; data selections are not flattened into one Case result.

`FlowStepCall`, `FlowFixtureActionContext`, `TestStatus`, `TestResult`, `StepResult`,
`TestSuiteResult` and `StepReportEntry` are removed, without compatibility wrappers.
Native `FlowStepResult`/`FlowStepRecord` and NUnit's own types are unchanged.
Use `UPilotFlowReportService.WriteSuiteAsync` for optional exports; JSON exports keep
the original run envelope or Case summary. Markdown consumes the same evidence.
The executor still writes its authoritative reports independently of these exports.

## Delivery evidence

Deliver the source method identity, chosen builder parameters, frozen plan or source
hash and exact selected IDs. Report source/parameter validation, Unity compilation
and actual business execution separately. If compilation or a run was unavailable
or unauthorized, record that boundary instead of treating source construction as a
pass. Do not add a custom runner, NUnit sequencing wrapper or another scheduler to
make the source executable.
