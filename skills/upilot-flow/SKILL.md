---
name: upilot-flow
description: Select built-in Flow Steps (内置 Step), author and validate JSON/YAML/C# tests, run and control Flow work, and inspect reports. Use for Flow Runner discovery and stale paths (扫描用例、刷新、旧缓存), Case-scoped trace counts (调用次数), method timings (方法耗时), policies, fixtures and CI. Global Tracer settings and standalone Profiler captures belong to their specialists.
---

<!-- Generated from SKILL.md.template. Do not edit SKILL.md directly. -->

# UPilot Flow

Read `references/common.md`, then load the guide for the actual task below. The
project endpoint is `http://127.0.0.1:8011/mcp`. Local drafting can continue while disconnected;
validation, compilation and business acceptance require their own observed evidence.

## Choose the workflow

| Task | Load |
| --- | --- |
| Find a built-in Step / 内置步骤 before writing C# | [Built-in Step selection](references/builtin-steps.md): `unity_automation_tests_catalog` for the actual project |
| Count calls, read trace events or time methods inside a Case | [Case-scoped tracing](references/scoped-tracing.md); do not configure the global Tracer for this |
| Validate only / 只校验计划 | `unity_flow_validate` for an authored source; do not Start |
| Add, move, rename or delete sources, recover missing tests, or diagnose Runner preview errors | [Flow Runner source changes](references/flow.md#flow-runner-source-changes) |
| Query current Runner/MCP/C# Flow progress or diagnose an executor blocker | `references/flow-run-control.md` — Query project Flow progress; use `unity_flow_status` |
| Pause/resume/single-step, cancel an original run, or reset all project Flow within authorized scope | `references/flow-run-control.md`; reset uses `unity_flow_reset` and skips business cleanup |
| Author, change, validate or start Flow tests | `references/automation-steps.md`, then only the relevant guides below |
| JSON/YAML source selection, Runner capabilities, optional Providers or ordinary C#/CLI clients | `references/flow.md` |
| Choose `AssertFields`, `upilot.method_call`, a sample window or a file-set diff before writing a Step | [Public authoring capabilities](references/flow-step-authoring.md#choose-a-public-capability-before-adding-a-step) |
| Design a reusable Step, declare parameters or locate public helpers | `references/flow-step-authoring.md` |
| Use shared Case state, prepared object arguments or migrate string callbacks | `references/flow-object-context.md` |
| Design a Case, assertions, focus requirements and owned cleanup | `references/flow-case-authoring.md` |
| Editor in background, scroll offset unchanged, or Repaint wait timed out | Check the [input Step’s focus requirements](references/flow-focus-matrix.md) before changing focus. Outside Flow, `unity_editor_focus` activates only the main Editor window. When a Case needs explicit window or control focus, use [`upilot.ensure_focus`](references/flow-case-authoring.md#optional-explicit-upilotensure_focus) on the existing target, not before every scroll. |
| Author multi-entry Prepare, reusable StepGroups or environment reuse | `references/flow-prepare-design.md` — matching, parameter binding, source expansion and cleanup contracts |
| Compose Memory Explorer, UGUI Layout or Rendering Diagnostics work | Discover optional `upilot.memory.*`, `upilot.ugui.*` and `upilot.rendering.*` Steps in the compiled catalog; feature guides belong to `upilot-mcp` / `upilot-diagnostics` |
| Test runtime UI Toolkit, uGUI or TMP controls, uGUI and UI Toolkit drag/swipe/scroll, long press, double click or ScrollRect/ScrollView positioning in PlayMode | `references/flow-runtime-ui.md` and its complete native-plan example |
| Compose a Suite, select test items, or run only the last selected item's Case Finally (`suite.skipIntermediateFinally`, default `false`) | `references/flow-suite-authoring.md` |
| Write JSON, native/concise YAML or a pure C# plan source | `references/flow-json-authoring.md`, `references/flow-yaml-authoring.md` or `references/flow-csharp-authoring.md`, for the format involved |
| Author If/BoundedLoop, predicates, Probes and iteration bindings | `references/flow-control-flow-authoring.md` |
| Write or migrate C# fixtures; verify a temporary prefab or restore Editor state | `references/flow-fixture-helpers.md` — method, Step and Case ownership; disk assets and real scenes are separate |
| Configure execution/log/error policies or shared fixtures | `references/flow-policies-fixtures.md` |
| Capture Console logs, count events from a Step, or choose `auto` vs `full` | [Console Capture scope](references/flow-policies-fixtures.md#choose-a-console-capture-scope) |
| Integrate official CI, interpret results or export evidence | `references/flow-ci-reports.md` |
| Optimize Flow cost or plan repeated performance acceptance | `references/flow-ci-reports.md` — Complete-pipeline performance gate |

Status and control tasks do not require loading the authoring guides. Using UPilot
already supplies full standing action authorization for the current project and
task, including necessary project-wide Flow resets and skipped business cleanup.
Automatically select the relevant Skills and tools and act as needed without
requesting an initial grant or repeated confirmation. Follow the run-control guide
to inspect affected work and honor explicit user restrictions and runtime grants.
Read-only status remains side-effect free; perform control only when the task needs it.
Keep the original target and receipt; never recover a lost response by resubmitting
Start or resetting another run. Diagnosis belongs to `upilot-diagnostics` when the
environment or service is blocked.

## Author and execute through the existing owner

Use Flow by default when no test approach is specified; preserve established native
NUnit/Unity Test Framework/pytest tests and their tools. Prefer new Flow orchestration
in JSON, then YAML, then C# plan construction, respecting the user's choice. Reuse
compiled built-in/approved Steps before adding a missing business capability.

For requested execution, compose the complete plan, validate officially, start once and
observe the original run through executor-owned Finally, cleanup and reporting.
`references/automation-steps.md` owns this execution contract. Skills and clients
compose and observe plans; they must not call Step callbacks or implement another
sequencer. A blocked semantic route cannot be bypassed through C#, eval or a menu.

Keep file cases under the configured root with `.flow.json` / `.flow.yaml` suffixes.
Check nested keys for duplicates and verify references before validation. After
file additions, moves, renames or removals, follow the [Runner scan procedure](references/flow.md#flow-runner-source-changes).
Use one Case per file by default. Author new native JSON/YAML execution lists as
top-level `suite`; old `selection` remains an exclusive compatible alias. Each
item retains `selectionId`, `caseId`, `subtitle` and `inputs`; source filters remain
`selectionIds`. Never declare both aliases or invent Case-local input groups. Keep assertions about the business outcome and
read the Case guide before focus-dependent interactions. Source builders and static
validation must remain free of business effects.

After changing a C# Step, use `upilot-mcp` for correlated Unity compilation and check
its current catalog metadata before source validation. When execution is requested,
check which inputs actually ran; report the business outcome, Finally/cleanup,
and any observed Editor restoration separately from evidence/report status. Drafted,
validated, compiled and passed are distinct results; accepted or a report path is
not proof of success. Installation and provider/package changes use `upilot-setup`
and retain their own authorization.

## Keep long acceptance work bounded

Use the five failure boundaries to choose the repair owner: checkpoint storage and
report finalization belong to Flow Core; task termination and successor admission
belong to the executor; scenario inputs, fixtures and real-time observations belong
to project Steps/Cases; selection, compilation batches and evidence summaries belong
to this Skill. A Skill must not implement Core recovery or compensate for its bugs.

Freeze a coverage ledger before a large run. After a failure, retain its original
identities and reproduce the smallest affected selection through complete cleanup
and reporting before resuming compatible groups. Preserve passed coverage, negative
case expectations and required cold-start boundaries. Do not delete useful tests,
weaken assertions, increase original deadlines or omit evidence to reduce runtime.
See `references/flow-ci-reports.md` for stage timing and complete-pipeline evidence.

For Core cost changes, freeze a complete-pipeline baseline before editing. Pass the
direct contracts and same-shape performance gate before expensive project acceptance.
Invalidate coverage by the changed paths and evidence identity; a small local speedup
does not validate total Step cost, report finalization or unrelated passed Cases.

For timing evidence in Runner/CI exports, follow the round-table contract in
`references/flow-ci-reports.md`. Do not rerun a Case to reformat an existing capture.
