# UPilot Flow clients and providers

FlowStep is an action/wait/assertion; FlowCase organizes Normal/Finally and data;
FlowSuite selects Cases/rows; FlowPlan freezes a validated schema-v2 definition;
FlowRun is one execution. `FlowStepExecutor` is the sole business owner. Read
`automation-steps.md` before authoring or running tests.

## Case authoring policy

For complete authoring walkthroughs, load only the relevant guide:
[Step design and parameter validation](flow-step-authoring.md),
[Case design, inputs and isolation](flow-case-authoring.md),
[Suite composition and selections](flow-suite-authoring.md),
[JSON cases](flow-json-authoring.md), [YAML cases](flow-yaml-authoring.md), or
[C# plan sources](flow-csharp-authoring.md). They share complete teaching resources
in [assets/flow-authoring](../assets/flow-authoring/README.md).

Advanced tasks use [native control flow](flow-control-flow-authoring.md),
[execution/log/error policies and fixtures](flow-policies-fixtures.md),
[run pause/resume/single-step](flow-run-control.md), or
[CI and verified reports](flow-ci-reports.md). Load only the applicable references.

For new Flow cases, choose **JSON first, YAML second, C# plan construction third**.
Default to a native FlowPlan v2 `<name>.flow.json` under the configured case root.
Use `<name>.flow.yaml` when the user or established project convention prefers YAML.
Use a C# plan source when programmatic generation or reuse of a pure existing builder
is appropriate; follow the explicit `[FlowPlanSource]` contract below. An explicit user
choice takes precedence. This policy does not request converting existing cases or
replacing established non-Flow tests.

Separate **case orchestration** from **Step implementation**. Inspect the compiled Step
catalog and approved project Steps first; compose their registered IDs, arguments,
assertions, data, Normal/Finally and budgets in the case. If those Steps cannot express
a required business action or assertion, implement only the missing reusable business
Step in C# using the public Flow bases and register it with
`[FlowStep("project.stable_id")]`. Normally inherit `FlowJsonStepBase` and declare
`Arguments` plus pure `ValidateArguments`; use `FlowReadOnlyStepBase` or
`FlowPhasedStepBase` for contracts requiring those bases. See `automation-steps.md`
and the installed authoring API for their lifecycle and phased-effect rules.

A new business Step does not require a C# case: keep its sequencing, parameters,
data rows and cleanup selection in JSON by default, or YAML next. Do not duplicate
existing Step capabilities, execute business actions in a plan builder or parameter
validator, or implement sequencing/timeout/cancellation/Finally/reporting outside the
sole Flow executor. Schema and Step argument validation precede execution for every
authoring format; a file suffix or C# declaration alone does not establish validity.

## Inputs and clients

- New MCP Operations require only `jobSpec.flowPlan`. `stepPlan`/`suitePlan` keys,
  even null, are retired. Submit the complete plan once and observe original IDs.
- Retired Step/Suite/Flow facade importers, routes and execution aliases are removed.
  `executionId`, schema-1 sources and historical active records are not converted.
- YAML uses `ImportFlowYamlPlanJsonAsync` / `RunFlowYamlPlanJsonAsync` and
  `FlowYamlClient` aggregate import. Freeze selected paths, data rows, options, source
  digests, fixture policy and budgets before one native compile/start. Do not run a Case
  loop in a client, reinterpret conditions in Python, or slice/prefix returned IDs again.
- C# constructs native schema-v2 plans with `FlowPlanBuilder` or `FlowPlanRequest`.
  `FlowPlanClient.RunAsync` delegates to `FlowClient.RunFlowPlanJsonAsync`; YAML and
  native C# share the same validated submission and original-owner observation.
  `FlowFixtureClient.UiAction` takes a registered `upilot.flow.ui.*` Step ID and literal
  string parameters; `BindRoot`/`RunAsync` binds one exact attached EditorWindow root.
  It performs no YAML import, template expansion or SharedBag output backfill.
  Custom actions remain registered Steps with native cleanup and metadata.
- Both typed clients return `FlowRunResult`, a read-only view of the original terminal
  envelope. Retain Case/data occurrences, warning states and business/cleanup/evidence/
  report outcomes. Read original checkpoints/reports lazily with `ReadEvidenceAsync`;
  no `TestResult`/`StepResult` projection remains. See [C# clients](flow-csharp-authoring.md).
- `FlowCli.RunAllFromCommandLine` is the complete YAML CLI: it observes the original
  terminal evidence before exiting. A submission-only CLI receipt is not CI success.
- `python -m upilot_mcp.flow_ci` validates, starts once and collects verified artifacts.
  Native NUnit/UTF tests and pytest keep their native responsibilities.
- The single Flow management window, source catalog and validator are clients. A panel, importer,
  fixture helper, Skill or Python test cannot own a second scheduler/reporter.

C# APIs run on the Unity main thread and keep applicable permissions, readiness and
resource checks. Prefer semantic MCP tools for Agent Editor work. Tool availability is
runtime discovery; never promise an old `unity_upilot_flow_*` alias before discovery.
A source API or compiled Bridge does not prove updated Python Server deployment.


## Current source formats

Save file-based cases as `<name>.flow.json` or `<name>.flow.yaml`, using lowercase
suffixes under the configured Flow Runner case root (default `Assets`). The YAML
suffix applies to both authoring forms below. Plain `.json`, `.yaml` and `.flow.yml`
are not case-discovery suffixes; configuration and external data retain their own
names, including `users.json` and `users.csv`. Update references and move Unity
`.meta` files together when renaming cases. The suffix enables discovery, not a
conversion between authoring forms or a claim that validation/execution succeeded.

There are two authoring forms, both compiled once to FlowPlan schema 2 by Unity:

- Native JSON / native YAML: `format: upilot.flow`, `schemaVersion: 2`,
  `caseDefinitions` and `suite`. The management window catalogs `.flow.json`
  and `.flow.yaml`; `unity_flow_validate` validates an explicit source without execution.
- Concise action YAML: explicit `schemaVersion: 2`, `name`, `steps/action`, optional
  fixture and inline/CSV/JSON data. `unity_flow_yaml_import` uses
  `upilot.flow.yaml-import/4`, exact supplied `sources` with path/Base64/SHA256 and
  `options.configurationPolicy=project-defaults`. No directory selection inference.
  External data is frozen with its resolved path, bytes and SHA256. Source receipts,
  normalized source, frozen rows, returned Case/selection IDs and authored plan must agree.

Native YAML byte import uses `upilot.flow.yaml-import/3` with
`sourceFormat=native-yaml`. These contract numbers distinguish two current input forms;
they do not authorize `/1` or `/2` compatibility. Import never starts or acquires a fixture.
Submit its complete returned authored plan through the normal Operation contract.
Step IDs use `upilot.flow.ui.*`; UI action/probe contracts are
`upilot.flow.ui-action/1` and `upilot.flow.ui-probe/1`. Metadata and arguments are JSON.
Effective execution policy is `upilot.flow.execution-policy/2`; only implemented options
are accepted. The current CLI reads exact `-upilotFlow.*` flags and `UPILOT_FLOW_*`
environment variables; `.upilot-flow.json` and old environment prefixes are unsupported.

The package ships ten concise YAML examples, mirrored in the canonical test project.
They cover login, selectors/assertions, CSV, control flow, custom action/JSON, fields,
collections/layout, menus/commands, advanced menus and IMGUI. Optional native-menu
examples still require their explicit Provider. Compiling an example is not a UI pass.

## Flow Runner source changes

In **UPilot → Flow Runner**, check the configured directory and source types.
File discovery covers the chosen folder under `Assets` or a registered UPM
package. C# discovery uses loaded Editor assemblies when enabled.

| Change or symptom | Action |
| --- | --- |
| Added, moved, renamed or removed a file, or changed the root | Select **扫描用例** to discover the current file set. Check references in Suites, StepGroups, external data and CI jobs. |
| Edited an existing file in place | While idle, use **刷新** from the scan dropdown to reread known files. A missing inventory, a different root or re-enabling file discovery can trigger a scan. |
| An old path appears after reopening, or refresh reports `FileNotFoundException` | Check the path against the project and its installed packages. A reopened window can restore an earlier snapshot. For a moved or removed source, scan again. Investigate remaining missing references at their owners. |
| Preview reports `Duplicate JSON property` | Inspect the original file with a duplicate-aware parser. Check nested objects and compare the conflicting values with the Case intent before retaining one. Refresh after fixing the source. |

Wait for a complete scan. Check diagnostics and compare the affected groups,
source paths and test items with the intended changes, including removed paths.
Check search and tier filters if an item is missing. Review the highlighted count
before running because hidden selections can still run. Preserve the original
diagnostics and use the Runner to rebuild the catalog. Avoid editing its cache.

For file validation, use `unity_flow_validate` on the affected plans, including
plans that reference changed StepGroups. Inspect diagnostics and execution
support in the target project. Report what you actually verified in the window,
in validation and in any requested runs. Keep inspection and validation free of Start.

## C# plan sources in Flow Runner

Flow Runner's manual case scan also reads compiled methods explicitly marked with
`[FlowPlanSource]`. It never searches arbitrary C# text, invokes unmarked methods to guess their
return values, or uses NUnit `[Test]` / `[TestCase]` as Flow declarations. Unmarked
builders and NUnit tests remain outside this catalog. The configured root restricts
file discovery only; C# discovery uses loaded Editor assemblies.

A declaration must have a unique stable nonblank ID and a public static nongeneric,
method on a public nongeneric type returning `string`, normally parameterless. Return one complete
native FlowPlan v2 JSON document. Wrap existing parameterized builders explicitly;
the [complete C# authoring example](flow-csharp-authoring.md) includes the builder
and its parameterless `[FlowPlanSource]` wrapper, with no missing project helper.
The wrapper does not need NUnit or another execution adapter. Its type initializer and builder
must be quick, synchronous and free of business effects, IO, waits, resource acquisition
and run submission. Construction may read necessary main-thread Unity facts without
changing them. `BackgroundSafe = true` opts into worker display construction; all helpers
and initializers must be worker-safe. Existing sources default to main-thread construction.
Optional `CaptureMethod = nameof(Capture)` names a public static nongeneric parameterless
string method on the same type, called once per source on the main thread. With capture,
the builder must accept exactly one string snapshot. See the C# authoring guide for the
threading contract. Purity is an authoring contract, not something reflection can prove;
cancellation cannot interrupt a blocking synchronous builder on either thread.

Declaration discovery reads metadata only, without calling the source method or initializing
its owner. Flow Runner scan/refresh discovers once on a worker and reuses that metadata for
every source. It calls each selected valid builder once on its declared display thread,
after optional main-thread capture, and parses its returned JSON on a worker into Case/Selection/Step
presentation data. First load without a cache follows the same path. No Flow compiler,
Step registry, parameter/business validation, fixture preparation or execution is involved.
Invalid signatures and duplicate IDs remain visible without invocation. Builder exceptions,
empty/oversized output and syntax failures leave a visible failed source, log the original
error, and do not prevent later sources loading. Readable but invalid business content stays
visible for inspection and will be checked when Run is clicked.

The main-thread C# APIs are:

- `FlowExecutionService.DiscoverCSharpFlowSources()` reads declarations only.
- `await FlowExecutionService.PrepareCSharpFlowSourceAsync(source, token)` constructs
  once, validates and returns a `FlowPreparedCSharpSource` containing the frozen JSON
  internally and a public presentation `Catalog`.
- `await FlowExecutionService.ValidatePreparedCSharpFlowSourceAsync(prepared,
  selectionIds, token)` validates that exact JSON without invoking the builder again.
  Null IDs mean all selections; an explicit empty list or missing ID is an error.
  A successful result supplies `authoredPlanJson`, `planHash` and `hashFormat` for the
  existing official Start API under its ordinary authorization and admission rules.

The window caches complete presentation snapshots in memory and on disk. Clicking,
expanding and reopening (including after Domain Reload) do not invoke builders or validate.
Legacy declaration-only snapshots remain visible until explicit scan/refresh generates
their content. Scan/refresh rebuilds selected sources once and replaces the display snapshot
after reading completes. Closing during replacement retains the previous display snapshot.
Run captures and constructs selected sources afresh on the main thread at the configured preparation boundary,
validates the frozen JSON and uses that same content. An attempted Start consumes its preparation before dispatch; an
uncertain Start is never retried automatically. Removed selections are rejected rather than
silently dropped. Presentation data, including a generated count, never authorizes execution.

Files run in path order, followed by C# declarations in stable source-key order, with
each source's selected rows in document order. On Run Selected/Run All, the window freezes
one control policy from Flow Settings before async preparation and applies it to every
source, including single-source runs. Runner case/Step continuation and failure-pause
settings override authored run options. Flow Settings independently select eager or
before-case preparation for JSON/YAML and C#, supporting all four combinations.
Main file content, selected identities and order are fixed first; deferred dependencies,
business configuration, validation and compilation are captured at preparation.
Existing settings assets retain eager defaults; new projects default to deferred.
Structural, argument, mode, fixture and current-configuration admission checks
remain required. Generic `ValidateFlowSourceSetAsync` and direct C#/CLI callers retain
authored policies and still reject incompatible policy combinations. Runner submits one
source batch to the sole Core executor; it never loops over Starts in the window/client.
Each prepared plan retains its original hash, admission and recovery checks. Shared
fixtures, cross-case outputs and whole-plan C# builders remain preparation groups.
External-data rows expand at preparation; explicit indexed selections require matching
old row contents. Uncertain preparation/start dispatches are not replayed on reload.
Preparation failures follow the frozen case continuation choice; unverified cleanup
always blocks the next unit. Direct complete-plan APIs still require a complete plan.
The package's canonical test project
contains eight explicit wrappers for capability/reload, Editor UITK/IMGUI, runtime
UITK/UGUI/TMP and thin-Step plans. Runtime wrappers require a saved authorized active
scene when generating the plan. Discovery of a wrapper does not establish execution
capability or acceptance.

## Optional modules

Base Flow, JSON/YAML, typed ordinary UI Toolkit, selectors and IMGUI are built-in components.
There is no master feature gate. Retired Flow keys and symbols are not recognized or migrated.
Do not implicitly alter symbols or install packages.

| Component | Request / compile requirements |
| --- | --- |
| Ordinary Flow + typed UI Toolkit | No old Flow macro or official UI test SDK requirement; individual controls keep actual API limits |
| Official UI Toolkit Test Framework | `UPILOT_FLOW_UITK_NATIVE`, matching Unity 6000.3 with UI SDK [6.3,6.4) or Unity 6000.4 with UI SDK [6.4,6.5), and UTF |
| Official Menu Steps | Same Editor, SDK and request requirements as the official UI Toolkit provider |
| InputSystem provider | `UPILOT_FLOW_INPUT_SYSTEM`, InputSystem [1.19,1.20), UTF |
| UITK + InputSystem provider | Both requests, a matching official UI Toolkit provider, InputSystem [1.19,1.20), and UTF |
| IMGUI capture/actions/Steps | Built in with separate assemblies, no request gate; native API/Host/Hook capability is checked during the original committed phases |
| Native NUnit/UTF fixtures | Actual UTF package; not a replacement business executor |

Use `uitoolkit-official-6.3` with the 6.3 fixture provider and `uitoolkit-official-6.4` with the 6.4 fixture provider. The matching fixture session and driver are frozen in the accepted plan. The combined provider also uses the explicit `input-system` driver for supported keyboard actions.

Project requests live only in `features.flow.providers.uitkNative.requested` and
`features.flow.providers.inputSystem.requested`. Explicit Apply saves those requests and
projects the two symbols for the selected build target; reads never change symbols or
install packages. Missing requests default to false; symbols never supply a request.
There is no migration preview, conflict resolution or conversion entry point. Apply only
updates the two current keys and symbols, preserving unknown configuration and all other
symbols without interpreting or cleaning them. Package version defines remain internal to
adapter assemblies; callers do not maintain them. Discovery uses provider registrations
without creating fixtures/devices or installing IMGUI hooks. Ordinary modern-control
examples retain their Unity API gate, without an official test SDK gate.

Requested, supported, compiled and currently available are separate observations.
Available remains Unknown until real admission. Synthetic UI events, semantic typed value
writes and official input are different capabilities. An official-only requirement must
reject unsupported work before effects, never silently fall back. InputSystem device
queue/update receipts do not prove native EditorWindow keyboard delivery; the explicit
UI bridge has its own semantics. Native invocation/lease/result identity cannot be replaced
by a Task or constant. Keep the original fixture and resource owner.

Declare whether the selected input path requires OS foreground as well as Unity
window/view and control focus. Foreground-dependent desktop input and drivers
must verify the exact native foreground host; internal focus or an activation call's
return does not prove it. Verified background component-event paths may retain the
current desktop foreground, subject to their actual driver/update requirements, but
must not stand in for desktop-input acceptance or bypass a denied foreground check.
Cross-application recovery needs observed external foreground changes; internal
control/window switching alone does not establish that coverage. See the
[focus layers and acceptance requirements](flow-case-authoring.md#acquire-focus-only-when-the-interaction-requires-it).

## Unsupported and historical behavior

The old Step executor facade, Flow Scheduler/IAction registry, host-window manager,
independent Escape watchdog, second runner/window and Python business sequencing are
retired. No automatic retry or guessed window/selector fallback is introduced.
RetryCount and unused watchdog/retry settings are removed; whole Steps and terminal
runs are never automatically replayed. Focus-dependent actions retain their original
receiver and event progress, with an initial acquisition plus at most three focus
recovery attempts under the original deadline. Only verified missing input may be
replayed; applied text and commands are not blindly repeated. See the
[Case focus policy](flow-case-authoring.md#acquire-focus-only-when-the-interaction-requires-it).
Headed presentation alone does not focus a fixture; the dependent action establishes
and verifies window/view and control focus when needed.

Typed values, list reorder, column width and masks are semantic mutations with explicit
readbacks. Built-in command events are synthetic, and delivery is not proof of business
command success. Check the registered Step description and exact target capabilities.

IMGUI uses the retained exact Host and explicit selectors. Supported native selectors
are `gui(button|label|toggle|textfield|textarea|dropdown|slider)` with exact text and/or
nonnegative filtered index, plus `gui(focused)` with actual control ID. Empty selectors,
control_name and guessed groups are unsupported. `imgui_type` appends unless explicit
string `replace: "true"` is supplied. Each focus/input/repaint is a committed phase.
An original skipped Cleanup leaves release unverified. Physical detour removal on domain
or process destruction is technical teardown, not business cleanup or recovery.

Historical files remain on disk without legacy readers or execution aliases. Current
queries read only current native history and never restore historical activity. Keep original artifact IDs, bytes, hashes and outcome dimensions;
reports use only their explicitly declared current paths. Failure-site
screenshots use the owner's exact eligible Snapshot chain: Skip has no pixels; errors
remain errors. First hard Finally failure skips remaining business teardown and does not
allow a client to secretly close windows/devices afterward.
