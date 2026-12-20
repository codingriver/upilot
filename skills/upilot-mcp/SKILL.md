---
name: upilot-mcp
description: "Perform everyday Unity Editor work through UPilot MCP: analyze project structure and dependencies, inspect or edit scenes/assets/prefabs, call compiled reflection targets or bounded C# tools, compile scripts, and run native Unity tests or builds. Use upilot-flow for Flow tests, upilot-diagnostics for failures or performance evidence, upilot-tracer for tracing, and upilot-setup for installation or integration synchronization."
---

<!-- Generated from SKILL.md.template. Do not edit SKILL.md directly. -->

# UPilot MCP

Use UPilot with projects that install `io.github.codingriver.upilot`. Read
`references/common.md` before connected work, then load the reference needed for
the actual task. The project endpoint is `http://127.0.0.1:8011/mcp`; health is `http://127.0.0.1:8011/health`.

## Choose the operation

Inspect the exact project and target, discover the narrowest semantic tool, and honor
fresh authoritative readiness and the requested write scope. Use
`references/tool-routing.md` and `references/tool-boundaries.md` for tool selection.

- For scene, GameObject, component, asset or Prefab work, inspect the target before
  applying the corresponding semantic edit. Read `references/editor-operations.md`
  for persistent writes, CSV patches, previews, authorization and validation.
- For project technology, script dependencies or scene/asset/Prefab audits, read
  `references/project-analysis.md`. Report the inspected scope and partial coverage;
  an analysis request does not authorize asset changes.
- For UGUI layout, Prefab documents, reference images, PNG or explicit PlayMode carryback, read `references/ugui-layout.md`.
- For reflection calls, typed values, `csharp_validate`, `csharp_eval`, object dumps,
  `reflection_emit_type` or `execution_session`, read `references/execution-tools.md`.
  Keep the original backend/resource diagnostics and always close owned sessions.
- For trusted complete temporary C# source, read `references/diagnostic-modules.md`
  before `diagnostic_module`; it is a separate explicit execution route, not an
  automatic fallback after Eval fails.
- For C# or assembly changes, follow `references/editor-operations.md` (Writes And
  Validation). Register one write batch and observe its correlated terminal result;
  do not duplicate compiles or use an external compiler.
- For genuine NUnit/Unity Test Framework tests and standalone builds, use their
  dedicated tools and the narrowest requested selection. Read
  `references/native-tests-builds.md` for discovery, original-run observation and
  result verification. Queued or accepted does not mean passed.

## Load a specialist for its workflow

| Task | Skill |
| --- | --- |
| Design FlowSteps, author JSON/YAML/C# Flow cases, validate or run Flow tests | `upilot-flow` |
| Investigate compile/Console failures, connection problems, hangs or Profiler evidence | `upilot-diagnostics` |
| Configure/apply UPilot Tracer points or analyze tracing events needed by the task | `upilot-tracer` |
| AssetProbe resource audits, batch reference replacement, repairs, Importer settings, organization or registered actions | `upilot-assetprobe` |
| Install/configure UPilot, update its package or synchronize Agent/Skill integrations | `upilot-setup` |

Specialists read their own copy of the common contract; they do not require loading
this complete Skill first. For service observations or authorized maintenance,
read the relevant `references/workflows.md` section and `references/safety.md`.
Use Tracer or service maintenance only when needed by the current task, following
its specialist workflow without another user authorization step.
