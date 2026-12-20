# Design Flow Cases

Read [the shared Flow contract](automation-steps.md) first. A FlowCase defines one
reusable business scenario with typed parameters, a Normal tree and a Finally tree.
A Selection chooses that Case and supplies one concrete set of inputs. A complete
plan contains the Case definitions and the Selections to execute.

Use one Case per JSON/YAML file as the default authoring and maintenance unit.
Keep its input variants in that complete plan. Group independent Cases in one
file only for an explicit Suite or a concrete need to submit them together;
sharing a feature name or test batch alone is not a reason to combine files.
See [Suite composition](flow-suite-authoring.md) for multi-Case plans.

Prefer JSON (`.flow.json`), then YAML (`.flow.yaml`), then a pure C# plan builder.
These formats express the same native FlowPlan v2 model. Changing format does not
change the executor, validation requirements or Case lifecycle. Respect an explicit
user choice and distinguish native YAML from the concise importer described in
[the YAML guide](flow-yaml-authoring.md).

## Choose a business boundary

Start with a statement such as: “Given a subtotal just below the free-shipping
threshold, quoting shipping returns the standard fee.” Identify the precondition,
the business action and an observable expected result before choosing Steps.

Use approved registered Steps when they provide those capabilities. Add a business
Step only for missing actions, observations or assertions; follow
[Step authoring](flow-step-authoring.md). A Case need not have a new Step class,
and a business Step need not own an entire Case.

Keep actions that form one business transaction in one Case when later actions
depend on earlier results. Split Cases when they have different business goals,
materially different setup/cleanup, or independently meaningful failure reports.
Do not split every Step into a separate Case or depend on a previous Case having
run successfully. Each selected scenario should establish its own preconditions.

Expected results must come from the business contract, approved examples or
independent test data. Do not compute the expected value by calling the same
production implementation that supplies the actual result. Include assertions
about the requested business outcome; successful Step completion alone may not
prove that outcome.

## Acquire focus only when the interaction requires it

For runtime UI Toolkit, uGUI and TMP locators, text/value assertions and a complete
consumer plan, read [Runtime UI](flow-runtime-ui.md). Runtime `UIDocument` element
names and control GameObjects do not use the Editor UI selector grammar.

Default to leaving focus unchanged. Read-only queries, assertions and actions that
do not depend on focus must not activate windows or focus controls as blanket setup.
Avoid repeated focus calls when the required target already has verified focus.

Treat focus as a mandatory runtime precondition for every operation whose event
reception, routing or expected behavior depends on it. This applies beyond text
entry: keyboard shortcuts/navigation, clipboard commands, menu or dialog interaction,
Game/Scene view controls and any similar operation require focus whenever their
actual behavior depends on it. Determine the dependency from the target's behavior,
not a closed list of control types or an assumption that only input fields need focus.
Distinguish three independently observed layers:

| Layer | Required evidence when the interaction depends on it |
| --- | --- |
| Operating-system foreground | The actual foreground native window belongs to the confirmed Unity process and the exact target host; another Unity window or another Editor instance does not satisfy this check. |
| Unity window/view | The intended Editor window, Game/Scene view or dialog is the active receiver for this interaction. |
| Receiving control/component | The actual text editor, keyboard receiver or selected runtime input has the required focus; verify caret/selection when relevant. |

Declare the intended input path and the deployed Step/provider's requirements before
execution. Desktop keyboard/text input, and any other OS-level input simulation,
driver or scenario whose routing requires foreground delivery, must verify the OS layer
first, then the Unity window/view and receiving control layers that apply. A control's
`Focus()`, Unity's remembered focused window, an EventSystem selection, or a successful
activation API call alone does not prove the complete chain. Re-read the actual
foreground identity after activation and before dependent input; on Windows, check
the native window identity and process ownership, not just a title or process name.
An unavailable or denied foreground observation is not success. If a required layer
cannot be verified, dispatch no dependent input and use the bounded failure/recovery
policy below.

Directly dispatched Unity UI events and semantic value writes have different coverage
from OS-delivered input. A documented and verified component-level path may operate
without OS foreground when its driver and tested behavior permit it; it must still
verify required internal focus, background update/device behavior and the actual
business result. Do not activate Unity solely because another input path would need
it. Do not infer background support from an API name, `runInBackground`, a queued
device event or one successful callback. Do not bypass a deployed driver's foreground
requirement, or silently substitute direct events/value writes after desktop activation
fails. Report the actual input path; component-event success does not establish real
desktop input, IME or system-shortcut coverage.

### Choose layers from the actual Step and driver

Inspect the compiled Step's `metadata.focus`: `inputPath`, `osForeground`,
`unityView`, `control`, `recoveryLimit` and `replayPolicy`. The complete built-in
[focus requirements matrix](flow-focus-matrix.md) is generated from that catalog.
Missing/empty metadata means unknown, not focus-independent.

| Current interaction | OS foreground | Unity view | Control |
| --- | --- | --- | --- |
| `upilot.editor_input` (keyboard or focus_set), `upilot.editor_keypress` | Required | Required | Required |
| UI Toolkit `type_text`, `press_key`, `press_key_combination`, `execute_command`, `validate_command`, existing `focus` | Required | Required | Required |
| IMGUI `imgui_type`, `imgui_focus`, `imgui_press_key`, `imgui_press_key_combination` | Required | Required | Required |
| `upilot.runtime_ui_input` (keyboard or focus_set, uGUI/TMP/UI Toolkit) | Not required | Not required | Required |
| Either text input Step with `strategy: set` | Not required | Not required | Not required |
| Explicit pointer click/drag/wheel paths | No extra acquisition | No extra acquisition | No keyboard focus prerequisite |
| Semantic value writes, assertions, queries, scene/asset APIs | Not required | Not required | Not required |
| Failure Snapshot evidence | Not required | Observe existing focus; skip if selected host is unfocused | Not required |
| Authored or general Snapshot | Not required | Depends on target/role/capture backend | Not required |

The current UI Toolkit synthetic, official-6.4 and Input System UI bridges retain
their three-layer keyboard requirements. IMGUI option selection uses three layers
when driven by keys; its explicit `fieldName` semantic path requires none. Menu
execution and arbitrary method/test calls delegate business behavior: a semantic
menu API call is not desktop keyboard navigation. Classify resulting dialogs,
Game/Scene interactions and custom providers by their actual receivers and routes.
Click handling or opening a window/menu may naturally change focus; “not required”
prohibits extra preparatory focus, not the operation's inherent behavior.

Evidence capture is observation-only: do not acquire/recover focus to change the
failure scene. Failure Snapshot needs the selected host already focused and records
an allowed Skip without pixels otherwise. Authored screenshots use the exact fixture
host, or require an existing window for the explicit focused-window role. General
Snapshot requirements depend on the backend: camera/render-texture capture needs no
focus; GameView end-of-frame capture rejects a focused SceneView. These paths have
zero focus retries and never substitute another target or fabricate fallback evidence.

### Text input strategies

For `upilot.editor_input` and [`upilot.runtime_ui_input`](flow-runtime-ui.md),
choose `strategy` separately from `mode` (replace or append). Prefer `focus_set`
for ordinary forms. It requests missing focus once before the write. Choose
`set` when focus must remain untouched. Both assign the entire result with the
normal notifying setter and verify readback. Neither retries nor simulates keys.
Editor assignment requires an exact UI Toolkit TextField. Use `keyboard`
(the compatibility default) for IMGUI, key handlers, focus recovery and delayed
editing buffers. The separate selector actions `type_text` and `type_text_fast`
keep their own arguments.

### Optional explicit `upilot.ensure_focus`

Use this built-in only when the Case needs a separately visible focus precondition.
Input Steps handle their own focus requirements. Do not prepend it to
every action. It targets one existing exact Editor host and an audited UI Toolkit
control or explicitly mapped IMGUI text receiver. It never opens a substitute window
or sends business input.

```json
{
  "kind": "Action",
  "nodeId": "focus-username",
  "stepId": "upilot.ensure_focus",
  "arguments": {
    "target": {
      "windowType": "Project.Editor.LoginWindow",
      "elementName": "username"
    },
    "requireOsForeground": true,
    "requireUnityViewFocus": true,
    "requireControlFocus": true
  },
  "timeoutMs": 10000,
  "cleanupTimeoutMs": 1000
}
```

All three booleans default to `true` **in this explicitly invoked Step only**.
`true` acquires and verifies missing focus; verified focus is not reacquired.
`false` does not require/acquire that layer, does not blur it, and cannot weaken
a later action's mandatory requirements. `elementName` is required for control
focus. `windowTitle`/`windowHandle` can disambiguate `windowType`; ambiguity fails.

- Window-only: set `requireControlFocus=false`.
- UI Toolkit control-only: set `requireOsForeground=false` and
  `requireUnityViewFocus=false`; the attached panel/control must be verifiable.
- All false is rejected; omit the Step. This driver's OS-host verification requires
  Unity view focus, so OS=true/view=false is rejected before activation.
- Mapped IMGUI control focus requires all three layers and a mapped text receiver.
  Buttons/toggles cannot be focused by a possibly business-changing repeated click.
- `EditorWindow.Focus()` may also activate its native host. A false OS flag does
  not promise that selecting a Unity view leaves OS foreground unchanged.
- Runtime GameObject targets follow the selected runtime strategy. this Editor-target Step does not accept a runtime selector.

Success proves focus at completion only. The consumer checks again and maintains
its own required layers while input is pending. Share the lower-level acquisition
helper; safe minimal replay belongs to the original input/action implementation.
Never reuse another Step by calling its `Execute`.

Opening or showing a window, locating a control or selecting an object is not proof
that it receives input. Acquire and check the required layers through registered plan Steps or
the action Step's executor-authorized phases, never during pure plan construction
or static validation. Never execute a focus-dependent operation until its required
focus is verified; apply
the bounded recovery policy below if focus cannot be established or is lost.
Maintain that precondition throughout the interval in which the operation depends
on focus, and verify it again after a window, dialog, target or interaction-context
change before continuing. A previous successful focus check is not sufficient after
such a change. Focus-independent operations retain the default of leaving focus alone.

Before focus-dependent interactions, remind the user to avoid clicking Flow Runner,
Console or other windows until the interaction completes. Keep focus stable while
the dependent interaction is in progress. Agent observation
must not activate Flow Runner, Console or another window during that interval.
If external interaction changes focus during a dependent operation, automatically
recover within the original operation sequence: reacquire the target window/view
and receiving control, restoring the exact OS foreground host first when required.
Recheck every required layer, verify any relevant caret/selection state, inspect
what effects occurred, then replay the necessary input or safely repeat the affected
action and verify the intended result before continuing.

The built-in limit is **one initial acquisition opportunity plus at most three
recoveries for the same exact receiver across the whole Case**, persisted by the
sole executor. An already-verified focused receiver marks the initial opportunity
as observed; later acquisition consumes recovery budget. Input, commands, explicit
`ensure_focus` and repeated Step/helper instances share that receiver's remaining
budget. A dependent operation sequence consumes this budget; it does not receive
three additional recoveries of its own. Different receivers have independent
counters. A custom provider may impose a stricter finite limit, not a fresh or
larger allowance.

Each recovery consumes one count before reacquiring focus and includes verification
and necessary safe replay. Failed acquisition and later focus loss consume the same
counter. Success, partial progress, a new helper or another Step cannot reset it.
Project code must not overwrite `__upilot_focus_budgets_v1`. Standalone helper tests
use local budgets and do not prove cross-Step persistence. Do not refocus on every poll or
use unbounded loops. OS activation, Unity window activation and control recovery
belong to the same attempt and must not each receive an independent retry allowance.
Any native activation fallback must also be bounded within that attempt, respect the
original owner/target guards and release temporary resources. Do not install a
persistent foreground-stealing loop. All attempts share the original Step/Case deadlines; reaching
either the retry limit or the deadline stops recovery and fails the affected Step.

Replay only the smallest input segment or action needed to reach the intended state. For text
entry, inspect the current value and caret/selection: resume a verified missing suffix,
or use a declared replacement operation when full replacement preserves the scenario's
semantics. Do not blindly append the full text again. For shortcuts, submissions and
other commands with side effects, first determine whether the action already occurred;
replay only when it is confirmed unapplied or its repeat safety is established. If the
recipient, applied effects or safe replay cannot be established, stop and report that
uncertainty rather than risk duplicate business actions. Successful refocusing alone
does not prove operation success.

For a scrolling performance Case **whose driver requires foreground**, place
`upilot.ensure_focus` immediately before sampling. The wheel Step checks the original
host before dispatch and only reacquires on loss, using the same Case/receiver budget.
Do not poll every GUI frame or wait to identify who took focus. If focus is lost
between wheel dispatch and repaint readback, never resend the wheel: retain it in
the interaction record, mark its timing sample interrupted, and report the number
excluded alongside P95 for clean moving repaints. If none remain, report no valid
P95, not zero. Log recovery/failure, not successful checks. This example does not
add a foreground requirement to other pointer drivers.

Implement recovery in the original registered Step's executor-authorized phases,
preserving its occurrence identity and original deadline. Do not invoke Execute again,
add an external client retry loop, start a new run, revive a terminal Step or bypass
focus/selection and handoff checks. Record each attempt, target, observed focus/input
state at each required layer, actual input path, activation denial/unavailable evidence,
replay scope and final result without exposing sensitive input. Preserve failure
and cleanup evidence when recovery is exhausted or unsafe. Cases deliberately testing
focus loss must explicitly define their expected recovery or rejection behavior.
Confirmed external interference alone does not establish a product defect; retain
uncertainty when its cause is unknown.
These are authoring requirements, not evidence that the deployed action Step already
supports recovery; verify its capabilities and implement missing business support
through the normal Step development workflow before claiming runtime coverage.

### Verify the claimed focus coverage

Distinguish moving focus between controls, switching Unity windows, and switching to
another OS application. Evidence from one does not establish the others. A claim of
cross-application desktop recovery must include an observed non-Unity foreground
before the action and an actual external foreground change during pending input,
followed by verified restoration of the original host/control, correct final text and
business outcome, and no duplicate applied input or commands. The interference must
be an explicit, controlled test action; ordinary Agent observation must not cause it.

When developing or accepting this capability, also verify repeated loss exhausts the
shared finite budget, activation denial or unavailable evidence stops dependent input,
and already-satisfied focus does not trigger redundant acquisition. Background-capable
component tests must observe the non-Unity foreground during delivery and assert the
result while leaving that foreground unchanged. Record the tested OS, Unity version,
provider and input path, and distinguish actual platform observations from injected
failure tests. Mark unexecuted paths/platforms as unverified; compilation, internal
focus assertions and direct event success do not replace these acceptance observations.

## Reuse a Case through Selections

Use several Selections of one Case when the business procedure and assertions are
the same and only inputs or expected data change. For the complete
[shipping example](../assets/flow-authoring/shipping.flow.json):

| Case | Selection | Inputs | Expected result |
| --- | --- | --- | --- |
| `shipping-fee` | `shipping/below` | `subtotal: 9999` | `expectedFee: 800` |
| `shipping-fee` | `shipping/threshold` | `subtotal: 10000` | `expectedFee: 0` |

The Case defines the quote/assert procedure once. Each Selection represents a
separate concrete execution of that procedure. Keep expected values in the
Selection inputs when they vary with the test data. Use a new Case when a scenario
requires a different meaningful procedure, rather than growing a generic tree of
unrelated conditional tests.

Native v2 uses `caseDefinitions` and `suite`; it does not accept `dataRows`,
`rowId` or `rowIds` as their orchestration fields. Keep identities stable and readable:

| Identity | Rule |
| --- | --- |
| `caseId` | Required nonblank string; unique across the plan's Case definitions |
| `selectionId` | Required nonblank string; unique across the plan's Selections |
| Selection `caseId` | Must reference a defined Case |
| `nodeId` | Unique across the entire plan, including all Cases and both Normal/Finally trees |

Identity comparisons are case-sensitive. Prefix node IDs with a Case name in a
multi-Case plan, such as `shipping/normal`, `shipping/quote` and
`shipping/finally`. Do not copy a second Case while retaining its node IDs.
All Case definitions are compiled, including definitions without a selected
execution; leaving an invalid unselected Case in the plan still blocks compilation.

## Separate Case inputs from Step arguments

Declare Case inputs with an object `parametersSchema`, including types, required
fields and supported constraints. Prefer `additionalProperties: false` so misspelled
inputs fail visibly. Use the supported schema subset; do not assume arbitrary
JSON Schema keywords are implemented.

`parameterDefaults` is an object and may be partial. A Selection's `inputs` object
overrides the defaults by top-level property; nested objects are replaced rather
than recursively merged. The complete result must satisfy the Case schema.
Defaults should express deliberate shared values, not hide missing scenario data.
Keep expected outcomes explicit when a shared default would make the test unclear.

Each Action has its own registered Step contract. Its static `arguments` provide
the baseline values, while `bindings` supply typed values from a literal, a declared
Case input or a preceding Step output. Each binding chooses exactly one of these
sources. An output binding must point to a dominating producer with a declared
output schema and a valid JSON pointer. Use Case-local outputs for Case-local work;
do not design implicit inter-Case output dependencies.

For `FlowJsonStepBase`, required static `arguments` must already be present and
schema-valid even when a binding will override them. The shipping assertion uses
valid static `actual: 0` and `expected: 0`, then binds actual from the quote's `/fee`
output and expected from the `expectedFee` Case input. See
[JSON arguments and bindings](flow-json-authoring.md) for the complete example.

## Place checks at the correct boundary

| Check | Where it belongs |
| --- | --- |
| Document grammar, supported fields, IDs, references and control structure | Official source/plan validation |
| Case input types and constraints | Case `parametersSchema` after defaults and Selection inputs merge |
| Step argument types and structural constraints | The Step's argument schema |
| Pure argument relationships, such as a minimum exceeding a maximum | The Step's pure `ValidateArguments` method |
| Current business state, an action's outcome and actual versus expected | Runtime Steps and assertions |

Parameter validation must be repeatable and free of execution effects. Do not use
it to open scenes, acquire resources, query mutable business state or execute the
business action. Runtime preconditions need explicit observation/assertion Steps
or checks inside the action before it changes business state.

Preflight can validate known Case inputs and literal values. Checks depending on
future outputs remain deferred; the executor validates actual merged arguments
before that consumer's resource acquisition and business effects. Inspect
`argumentsComplete` and `deferredChecks` instead of treating every successful
preflight as proof that all runtime values are already known. Do not depend on an
exact number of validator calls.

A negative subtotal can be an invalid parameter. A valid nonnegative subtotal whose
actual fee differs from the expected fee is a business assertion failure. To test a
business rejection path, provide valid test arguments and assert the requested
rejection outcome; do not rely on a malformed Case being executed.

## Make Normal and Finally explicit

Normal establishes the required state, performs the business action and checks its
observable result. Finally restores business state and releases resources owned
by this Case, including after partial setup or a failed assertion. Cleanup must
tolerate acquisition that never completed; do not release unrelated project state.
Use explicit Case inputs or a supported resource-ownership contract when cleanup
needs identifiers. Normal output bindings are not automatically available in the
separately compiled Finally tree.

An empty Finally is appropriate when the Case owns no transient resources or state,
as in the pure shipping teaching example. Resource-owning Cases need deliberate
cleanup. Keep business restoration distinct from framework-owned Capture cleanup,
and inspect both results. Finally is bounded: its first hard failure or timeout
stops remaining business cleanup. Do not claim restoration merely because Finally
was entered.

Choose timeouts for the actual action and cleanup. The complete plan's total budget
must also cover selected executions, dispatch, evidence and report overhead; let
the official compiler check the full plan. If a Case uses Capture, it must be its
first unconditional Normal action, outside branches and loops; at most one Capture
is allowed per Case. A nonempty Case log policy requires that Capture.

## Author and verify the complete plan

1. State the business goal, independent expected outcome and owned state.
2. Inspect available Steps and schemas; implement only missing business capabilities.
3. Define Cases, typed inputs, defaults, stable identities and concrete Selections.
4. Compose complete Normal/Finally trees with valid arguments and typed bindings.
5. Validate the source through the official API, resolve diagnostics and retain any
   deferred output checks. After changing Steps, verify Unity compilation and the
   registered catalog before assessing source validation.
6. When execution is requested, submit the complete plan through the official entry
   once and observe its original identity, business result, Finally and report.

Use the [JSON](flow-json-authoring.md), [YAML](flow-yaml-authoring.md) or
[C#](flow-csharp-authoring.md) guide for format-specific details. A C# builder only
constructs a plan; it must not execute Steps. Cases need no NUnit wrapper, per-Case
client loop or additional runner. Use [Suite authoring](flow-suite-authoring.md) to
compose multiple Cases and choose their executions. Follow
[the shared execution contract](automation-steps.md) for admission, cancellation,
cleanup and authoritative result reporting.
