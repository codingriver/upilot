---
name: upilot-tracer
description: Inspect or configure UPilot Tracer (MonoHook, 追踪器, unity_monohook_tracing_*), filters, stacks, existing events and temporary UI property diagnostics. Distinguish managed-call evidence from explicitly enabled sampled deltas; develop custom Providers. For Case-owned call counts or method timings use upilot-flow; for standalone Profiler captures use upilot-diagnostics.
---

<!-- Generated from SKILL.md.template. Do not edit SKILL.md directly. -->

# UPilot Tracer

Read `references/common.md`, then `references/monohook-tracing.md` before tracing.
For UI property changes, read `references/ui-properties.md`; use the temporary UI
diagnostic session without rewriting saved global point configuration.
For custom Provider development, read `references/provider-development.md` and inspect
the installed package's sample when needed. For resource/import, Editor pipeline or
Worker tracing, read `references/resource-diagnostics.md`. Developing or discovering
a Provider does not enable its hooks; runtime application retains the requested tracing scope.
Use the current project's Streamable HTTP endpoint `http://127.0.0.1:8011/mcp`; verify its identity.
In a UPilot context, `Tracer`, `追踪器`, and `the tracer` mean UPilot Tracer (`UPilot 追踪器`); MonoHook is the internal implementation technology or a preserved
compatibility identifier.

## Optional UPilot Tracer

- For “只读最近 10 条事件”, use `unity_monohook_tracing_events(maxCount=10, consume=false)`;
  do not configure, apply, clear counters or drain events. `apply=false` **saves** settings;
  it is not a preview. Inspect saved and installed state separately after a requested change.
- A call count or method duration attributable to one Flow Case belongs to `upilot-flow`
  (`references/scoped-tracing.md` there); it does not require enabling global points.
- A Hook is a technical method replacement, but the default per-point execution mode is `PassThrough`: built-in points must call the original method with unchanged arguments, return semantics, exceptions, and call count. Per-point `Intercept` is opt-in and only valid when the Provider declares interception support; tracing failures are isolated and must not block the original call.
- `自动注入追踪点位` is the master opt-in switch and defaults to disabled. Its Domain Reload and PlayMode timing switches take effect only while the master switch is enabled; manual `应用` remains available when automatic injection is off. Do not enable any automatic injection setting implicitly.
- Prefer narrow filters before stack capture or rate limits. Read the tracing reference
  for filter precedence, worker coverage and dropped counters. Use `references/common.md`
  for endpoint identity and `references/workflows.md` for deployment freshness, not a second startup path.

## Trace only what the current task needs

Discover the exact registered tools, inspect saved configuration and supported points,
then choose narrow point/target filters and bounded event counts. Apply or enable only
what the task needs, without another user confirmation. Retain original configuration for a temporary
session and follow the reference's restoration procedure. Report support gaps, dropped
counters and original failures separately from observed business calls.

Use `upilot-diagnostics` for ordinary Console, compile, Profiler or hang investigation;
use `upilot-setup` for installation, integration synchronization or package updates.
Before service maintenance, read `references/safety.md` and the relevant section of
`references/workflows.md`; necessary maintenance uses standing action authorization
and the independent effective runtime grant without another human approval.
