---
name: upilot-diagnostics
description: Diagnose Unity and UPilot failures, collect and compare bounded performance captures, and locate retained logs/reports through authoritative status and runtime evidence. Use for connection/deployment mismatch, compile/Console errors, hangs, shaders, snapshots and resource-cleanup diagnosis. Global method tracing belongs to upilot-tracer, Case-owned method timing to upilot-flow; installation and upgrades belong to upilot-setup.
---

<!-- Generated from SKILL.md.template. Do not edit SKILL.md directly. -->

# UPilot Diagnostics

Read `references/common.md`, then the reference for the actual task below. The project
endpoint is `http://127.0.0.1:8011/mcp`; its health endpoint `http://127.0.0.1:8011/health` is diagnostic only.

Start with the exact failure or measurement question and original project, operation,
compile or Capture ID.
Choose the smallest evidence query that distinguishes likely causes. Preserve current
facts and original exceptions before considering another dispatch.

| Investigation | Reference |
| --- | --- |
| Compile or Console errors, deployment/connection mismatch | `references/diagnostics.md` — Choose the diagnostic path |
| Long-lived logs, filtered ranges, another session's evidence | `references/diagnostics.md` — Persistent Console Capture |
| Unresponsive Editor or blocked command pump | `references/diagnostics.md` — Hang Diagnostics |
| Current Flow progress, executor blockers or the scope of stop/reset actions | `references/diagnostics.md` — Flow Progress And Stop Scope |
| Per-call timing or hit count inside a Flow Case | Use `upilot-flow` and its `references/scoped-tracing.md`, not a standalone capture or global event count |
| Memory Explorer snapshots, references, roots and comparisons | `references/memory-explorer.md` |
| Mesh/Renderer, batching candidates, frusta and isolated rendering samples | `references/rendering-diagnostics.md` |
| Profiler capture, telemetry and comparable performance measurements | `references/performance-capture.md` |
| Log/report locations, expiry, archival and cleanup boundaries | `references/evidence-retention.md` |
| Navigation, textures or screenshot comparison | `references/diagnostics.md` — Runtime Diagnostics |
| Snapshot/pixel/report trust and unavailable evidence | `references/diagnostics.md` — Acceptance Evidence |
| Owned tasks, bounded stop and terminal cleanup results | `references/diagnostics.md` — Queue Inspection And Cleanup |

Honor explicit diagnosis-only/read-only and no-repair restrictions. A missing
observation remains unknown; establish a recovery need before acting. Before an authorized service action, read
`references/safety.md` and the applicable `references/workflows.md` section; retain
original identities and deadlines instead of replaying uncertain commands.

Load `upilot-tracer` when tracing is needed to diagnose the task, without another
user request; preserve configuration and use bounded points, hooks and events. Use `upilot-mcp` for
necessary authorized source fixes and correlated compilation, `upilot-flow` for Flow
business plans and authorized Flow control/reset, and `upilot-setup` for installation or coordinated package updates.
For timing tables, round limits and external detail links, follow `references/performance-capture.md`.
Report confirmed cause, supported fixes, evidence paths and remaining uncertainty.
