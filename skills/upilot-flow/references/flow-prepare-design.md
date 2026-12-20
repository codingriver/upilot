# Multi-entry Prepare and reusable StepGroups

Implemented in the package. Confirm the loaded project catalog supports the required
Steps before preparing a plan. The public contract is IFlowPrepareStep; existing
Steps remain compatible without implementing it when unmarked.

## Separate source preparation from execution

Source preparation generates the complete plan, static inputs and observation
nodes and validates/compiles without scene, mode, Capture or business effects.
Future outputs remain runtime inputs. Do not prune by the environment observed
while generating: earlier Cases can change it. Suite fixture acquisition retains
its execution lifecycle and is not pure source generation.

After Case admission, establish context, ownership and original deadlines, execute
common Capture/setup, then select an entry once from fresh facts. Capture remains
the first unconditional Normal action, retaining the legacy prepare-mode exception.
Place the new preparation Sequence after common Capture.

## Step annotations

Use an existing Sequence; initially annotate direct child Actions only, with no
nested/loop preparation or cross-tree targets. Do not add business Case states.

| Field | Meaning |
| --- | --- |
| absent / prepare: false | Required action; entry selection cannot omit it |
| prepare: true | Optional environment action, executed when preparation is necessary |
| prepare: "check" | Match-only candidate; no Execute or business output |
| onMatchStartAt: nodeId | Forward target in this Sequence or reserved $end for its normal exit; true defaults to next sibling/end, check specifies it |

IFlowPrepareStep is optional for existing Steps but required for annotated ones.
Its bool MatchPrepareState uses a read-only context with frozen Arguments, original
identity and observations. Reuse argument/default handling and callback guards;
expose no writable Case.State, Outputs or resource acquisition. True means entry
available, not action success. False means observed non-match; unavailable
observations and exceptions fail explicitly. Sample quickly without IO, blocking,
polling or effects.

Consider candidates in reverse declaration order, selecting the first match. This
is authored priority, not inferred business progression. No match executes the
authored environment path. Never add undeclared mode switches or reroute after
business effects begin. Lower-priority candidates not sampled remain not checked.

Traverse the complete Sequence in its original order. Suppress only explicitly
optional environment actions before the selected target; never jump over required
actions in between. Match-only candidates are consumed during selection. Skipped
actions publish no fake outputs or receipts and acquire nothing to clean up.

Validate targets, interfaces and dependencies. Matching initially uses static
arguments, Case inputs and defaults, not future outputs. Required consumers cannot
bind optional producer outputs; use common observations for necessary current data.
Keep old plans compatible and reject ambiguous combinations with prepareMode.
Admission permits modes handled by declared actions without changing mode itself;
real actions still check their current preconditions after selection.

## Observation and ownership

- Case-wide Capture/monitoring belongs to common setup outside entry branches.
- Mode-dependent monitors belong at an appropriate common point; object-dependent
  monitors bind to the actual new session/object, not a previously ready object.
- Per-run logging and fixtures remain required. Incompatible fixture assumptions
  need business adaptation or rejection of reuse, not removal of guards.
- Observations of an omitted action are omitted and reported. Cases testing that
  evidence retain the cold path.
- Reload restores necessary subscriptions under the original owner without replaying
  business effects. Do not enable unrequested tracing hooks.

Core owns selection, scheduling, bounds, technical resources and reports. Project
Steps own environment meaning, fixture compatibility, request correlation and
business restoration. Skills only compose and observe complete plans.

## Bounds, recovery and verification

Keep the source-preparation budget. Bound the entire matching pass once by the
frozen ordinary Step default and remaining Case/batch time, not per candidate.
Include this pass and the worst authored path in compiled budgets. Actions and
Reload retain original Step/Case limits. Normal failure enters existing Finally;
hard Finally failure/expiry stops remaining business callbacks without renewal.
Logical timeout cannot physically preempt a blocked main-thread callback; use short
sampling and existing external supervision, reporting unfinished resources honestly.

Keep one complete execution-plan.json. The existing frame holds the selected
candidate and original deadline. A small nodeId/selected receipt retains the choice
for reports after the frame leaves; labels and skipped lists derive from the frozen plan. Do not duplicate plans, environments, skip lists, resources,
hash chains or write-readback verification. Reload keeps the original selection
and deadlines and does not redispatch effects.

Reports distinguish execution, environment reuse, unsampled candidates and omitted
evidence. Verify all entries, no-match, required interleaved actions, invalid
dependencies, matching failures, timeouts, Reload after dispatch, resource ownership
and old-plan compatibility. Compare complete Case cost at equal observation coverage.

Case-entry reuse does not implement cross-Case sharing. If Finally returns to
EditMode, the next Case still needs its cold path. Keeping a host across Cases
needs explicit Suite ownership/final cleanup, not silent removal of Finally.

## Reusable StepGroups

StepGroup is a source-level parameterized template, independent of Prepare.
Resolve it during official content preparation into existing Sequence/Action/control
nodes. Do not add a runtime group interpreter, executor, timeout, retry, Capture
owner or automatic resource scope. Use official source validation, then submit its frozen expanded plan.

Use project-root-relative paths, for example
Assets/FlowTests/StepGroups/shared.stepgroup.yaml. JSON may reference YAML and vice
versa through the same loader. Group files use .stepgroup.json/.stepgroup.yaml and
are not discoverable runnable .flow Cases. Do not use YAML anchors, tags or merge
keys to simulate file inclusion. Reject missing files, cycles, escaping paths and
existing structure-limit violations with the complete reference chain.

A proposed group document declares schema=upilot.flow.stepgroup, schemaVersion=1,
parametersSchema, optional parameterDefaults, ordered steps and optional explicit
output aliases. A call declares kind=StepGroup, a unique nodeId, path and necessary
arguments/bindings. Defaults are overridden by arguments, then declared bindings;
arrays/objects are replaced as typed values, not string-expanded or deep-merged.
Group-local input bindings refer to group parameters, not implicit caller inputs.
Future output bindings retain ordinary runtime resolution; Prepare matching inputs
must still be available at selection. Optional output aliases compile to actual
guaranteed producers with existing type/dominance checks.

Allow acyclic nested group references. Namespace local IDs and all node references
by the call path, including Prepare targets, bindings and predicates. Retain
Sequence boundaries; nested source groups do not authorize nested Prepare regions.
Each use has independent parameter/node instances even if immutable source parsing
is shared within one preparation request. Do not merge repeated actions.

An environment-only group may finish matching at reserved onMatchStartAt: $end,
meaning its own preparation Sequence exit. This does not omit required interleaved
nodes, exit the Case or jump into the caller. A larger group can contain that region
followed by required setup, business request and wait/assertion nodes; grouping does
not make these required nodes skippable.

A group containing Capture must still expand to the Case's unique first
unconditional Normal Capture. Repeated or misplaced Capture is a validation error,
not an invitation to silently deduplicate it. Groups containing only reusable
environment/actions can be used where the caller owns Capture separately.

Initially group definitions have no independent finally. Reference a cleanup group
explicitly from Case Finally; maintain actual resource dependency order and partial
setup safety. It inherits the original Finally bounds and cannot contain preparation
matching. Group completion does not release Case resources needed by later actions.
Groups share the existing Case.State and owner guards; template reuse does not make
business state keys reentrant or grant ownership of an existing environment.

All file loading/expansion shares the original content-preparation total deadline.
Budget execution from the expanded subtree without a new group allowance. Keep pure
low-level plan validation free of file IO: Runner, official source-preparation APIs
and C# authoring use the same resolver before complete-plan validation and one Start.

Freeze the same expanded execution-plan.json for validation, execution and Reload.
Retain minimal call/source location mappings, not duplicate source documents, hash
chains or per-Step copies. In-flight runs never reread edited group files; subsequent
preparation reads current dependencies. The runtime rejects unresolved references
instead of interpreting them or letting a client invent a replacement runner.

Show collapsible group summaries plus real child Step failures and source locations.
Test mixed formats, project-relative resolution, parameter isolation, local reference
rewrites, nested/cyclic references, Capture constraints, explicit cleanup, $end,
required nodes, timeouts and source edits across Reload. Measure authoring reduction
separately from execution speed; equivalent steps still execute under the same owner.



## Executable source shape

```yaml
schema: upilot.flow.stepgroup
schemaVersion: 1
parametersSchema:
  type: object
  additionalProperties: false
  properties:
    scenePath: {type: string}
parameterDefaults:
  scenePath: Assets/Scenes/Launch.unity
steps:
  - kind: Action
    nodeId: edit
    stepId: upilot.enter_edit_mode
    arguments: {}
    prepare: true
    onMatchStartAt: open
  - kind: Action
    nodeId: open
    stepId: upilot.open_scene
    arguments: {}
    bindings: {scenePath: {input: {name: scenePath}}}
    prepare: true
    onMatchStartAt: $end
```

Reference this with `kind: StepGroup`, a unique `nodeId`, `path`, and optional
`arguments` / `bindings`. Group defaults < invocation arguments < bindings; arrays
and objects replace as complete typed values. Group input bindings substitute into
the existing Step bindings. Output-dependent values retain the group parameter
schema constraints and are checked when the original executor resolves them.

Optional `outputs` aliases use `{nodeId: localProducer, scope: currentCase,
path: /field}`. A caller binds `{output: {nodeId: groupCall, scope: currentCase,
path: /alias}}`. Only guaranteed mandatory producers may export; unused exports
are validated too. There is no group Finally: explicitly reference a cleanup group
from Case Finally. One Capture at Case start remains mandatory when using log rules.

Native JSON/YAML and C# source preparation share the expander. The C# helpers are
`FlowPlanBuilder.StepGroup` and `FlowPlanBuilder.Prepare`; the low-level compiler
does not read files. Use `unity_flow_validate` for source preparation and the returned
`authoredPlanJson` for complete Operation validation/Start. Do not pass unexpanded
StepGroup references directly to low-level Start.

Paths are relative to the project root, use .stepgroup.json/.stepgroup.yaml, and must
remain inside that root. The initial implementation rejects linked/reparse paths.
Definitions are read once per preparation request; missing files and reference
cycles fail before execution. No runtime group-file reload or background cache exists.

Runner folds expanded Sequences, shows group source paths and individual Steps,
and displays live Prepare choices. Case summary `prepare` and history distinguish
matched, notMatched, notChecked and skipped; absence in older reports remains unknown.
Shared group reuse reduces authored configuration; actual execution savings come
from omitted environment actions, not from the template reference itself.
