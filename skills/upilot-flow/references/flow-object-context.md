# Shared Case context and prepared Step arguments

Use this guide when writing a new object Step or migrating string callbacks.
Read [Step authoring](flow-step-authoring.md) for schema and lifecycle conventions.
The existing Flow executor owns every callback, phase, deadline and persistence
boundary. `FlowObjectStepBase` is an authoring adapter on that owner.

## One parameter preparation path

For each actual Step occurrence, the executor prepares `context.Arguments` before
runtime validation and Execute:

1. Read the compiled Action's static `arguments`.
2. Overlay its declared, resolved `bindings`. Sources remain `literal`, Case
   `input`, or committed predecessor `output`, with existing scope/type rules.
3. Materialize declared top-level defaults only for missing fields. Explicit null
   stays null and must satisfy the field schema.
4. Validate the effective object and pure cross-field business constraints before
   resource preparation or business execution.

`context.Inputs` is an alias of the same effective object. Business code reads
`context.Arguments.Integer("count")`, for example; it does not search Case inputs,
predecessor outputs or defaults itself. The same instance is reused by Poll,
committed phases, GetError, Cancel and Cleanup within that domain. It is immutable:
later State changes do not silently rebind an already-started Step.

The adapter preserves the existing static-required contract: a required argument
must have a schema-valid value in Action `arguments`, even if a declared binding
overrides it. Case selection inputs override Case `parameterDefaults`. There is
no implicit merge of every Case input into every Step, and no new State binding or
JSONPath syntax.

## What is shared

| API | Meaning and lifetime |
| --- | --- |
| `context.Case.Definition` | Immutable compiled Case definition |
| `context.Case.Inputs` | This selection's effective Case parameters; not all Step inputs |
| `context.Case.State` | Shared runtime business values, isolated per Case activation |
| `context.Case.Steps` | Prepared Step views keyed by actual occurrence ID, including loop identity |
| `context.Arguments` / `Inputs` | Current occurrence's frozen effective input object |
| `context.Checkpoint` | Current occurrence's recovery facts, including its active writable draft |
| `context.Outputs` | Published outputs only after success and verified cleanup |

State supports `Get`, `Contains`, `Set`, `Remove` and immutable `Snapshot`.
Use `FlowJsonValue.EmptyObject.With(...)`, `ArrayValue(...)`, `From(...)` and `Null`
for structured values. `With` and `Without` return new immutable values. Missing
properties return a missing reference; explicit JSON null is `FlowJsonValue.Null`.
Typed accessors reject coercions and preserve Int64 precision, including numbers
larger than 2^53. Values and snapshots expose no mutable dictionary or XML tree.

State writes, checkpoint saves and output proposals retain the owner's callback,
occurrence, thread and deadline checks. Poll, Validate, GetError and Restore remain
read-only. A retained predecessor Step cannot publish or save as the current Step.
Reserved framework state keys remain protected. State is shared business/recovery
state, not a transactional result: an accepted failure draft can retain recovery
facts. Successful outputs have the stronger publication rule below.

`context.PublishOutput(...)` buffers declared, schema-checked outputs. They remain
invisible until the original executor accepts both successful business completion
and verified cleanup. Failure or cancellation does not publish pending outputs.
Use plan bindings to consume predecessor outputs rather than manually selecting
their parameter source in business code.

## Minimal object Step

```csharp
[FlowStep("example.counter.add")]
public sealed class AddCounterStep : FlowObjectStepBase
{
    protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
        .Integer("amount", 1);
    protected override FlowArgumentSchema Outputs => new FlowArgumentSchema()
        .Integer("total");

    protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
    {
        long total = checked((context.Case.State.Get("total")?.Integer() ?? 0)
            + context.Arguments.Integer("amount"));
        context.Case.State.Set("total", total);
        context.PublishOutput("total", total);
        Succeed();
    }
}
```

Use `Observe(FlowCommittedPhase, FlowStepContext)` for the next owner-committed
phase. Resource-owning implementations retain `OwnsTransientResource` and
`Release(FlowCommittedPhase)`; read `phase.StepContext` there. Do not add a private
Tick loop or call Step callbacks directly. `IFlowObjectStep` is the opt-in contract
for specialized phased implementations; it does not grant extra write authority.

## Reload, compatibility and serialization

Within a Case activation, immutable parsed values are cached and shared; the
executor bounds its parse cache. Buffered State/output changes are encoded once
at the existing callback commit boundary. Persistence workers receive frozen
snapshots, never live mutable business objects.

Domain Reload necessarily creates new managed objects. The executor reconstructs
Case/Step views from the accepted checkpoint and frozen bound-input evidence,
without resolving earlier bindings again. Object identity survives callbacks in
one domain, not Reload. `FlowObjectStepBase`, like `FlowJsonStepBase`, advertises
active-Step recovery as unsupported; Case reconstruction does not implement
arbitrary business-resource restoration. A specialized recoverable Step must
implement the existing recovery contract explicitly and retain original receipts.

Existing `FlowJsonStepBase` and `IFlowStep` string callbacks keep working and
interoperate with the same accepted State. Legacy context JSON is built on demand;
new object Steps avoid requesting it. Migrate a Step only after confirming its
schema, bindings, cleanup and extension behavior. Do not add the object interface
to a public base if doing so bypasses existing subclasses' string overrides.

JSON/YAML and MCP wire formats remain compatible. YAML is parsed and normalized
into the existing native FlowPlan request, then compiled into Flow definitions;
it is not reparsed from YAML on each Step. The wire/request/checkpoint/report
boundaries still use JSON and still have serialization costs. This change does
not promise one physical parse for the entire transport and recovery pipeline.
For an external JSON string use `FlowAuthoringServices.ParseValue` once at its
boundary and retain the immutable value; do not repeatedly convert an existing
Flow value to a string and parse it back.

## Acceptance when changing this contract

Use the repository's `flow-object-context.flow.json` for object/legacy mixing,
repeated selections, loop occurrences, defaults, integer precision, callback write
guards, expected failure, output isolation and assertion compatibility. Use
`flow-object-context-reload.flow.json` for Case reconstruction across explicit mode
boundaries. These plans use the original Flow owner. Preserve its complete
cleanup/report evidence and compare the unchanged execution-cost benchmark before
claiming an end-to-end performance improvement.
