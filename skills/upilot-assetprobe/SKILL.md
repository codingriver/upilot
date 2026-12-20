---
name: upilot-assetprobe
description: Analyze, edit and execute Unity resource operations with AssetProbe, including audits, exact Sprite/reference replacement, Prefab and missing-reference repair, Importer settings, object fields, resource organization and registered actions. Use frozen previews and original operation results; compose multi-step recipes through Flow. UI property tracing belongs to upilot-tracer.
---

<!-- Generated from SKILL.md.template. Do not edit SKILL.md directly. -->

# UPilot AssetProbe

Read `references/common.md`, then `references/asset-audits.md` for audits or
`references/asset-operations.md` for editing, resource actions and recipes. Use the verified project's
Streamable HTTP endpoint `http://127.0.0.1:8011/mcp`.

AssetProbe is the **资源分析、编辑与执行工作台** built-in Editor plugin. It defaults to disabled.
Observe `unity_assetprobe_status()` or `unity_capabilities_get` before scanning;
do not enable the plugin automatically or bypass a disabled plugin through reflection.
Manual activation is in UPilot's advanced plugin settings. For an existing standalone
AssetProbe installation, read `references/migration.md` before package changes.

The original audit tools are `unity_assetprobe_scan`, `unity_assetprobe_status`,
`unity_assetprobe_results`, and `unity_assetprobe_cancel`. They retain their scan identities.
Use `unity_assetprobe_operations_catalog` to discover the installed editing/action adapters,
their typed schemas, optional dependencies, preview coverage and current availability.
The plugin has one enabled switch, without separate read/write/execute product modes;
project write access and each operation's explicit target scope still apply.

For writes, submit one typed preview and consume its plan/token once. Query or cancel
the original operation with `unity_assetprobe_operation_status/results/cancel`.
The first failure stops subsequent business effects, reports a visible red error and
writes failure logs. Do not retry, compensate, roll back, perform failure-effect probes,
or retain a retry environment. The user handles the current assets and starts a new preview.
Read the operations reference for normal readback, partial effects, cleanup and Flow delegation.

Choose one supported audit and an explicit scope. Never infer targets from the current
Selection or use saved GUI settings as hidden MCP inputs. Pass rules as `none` or an
explicit `inline` template. The catalog identifies the actual available modes and
options; the three statistics/configuration display modes are not scan commands.

Generate one UUID `scanId`, obtain `expectedServerLifecycleId` from the current
`unity_mcp_status.bootstrapReceipt.serverLifecycleId`, and keep that identity and
the frozen timeout. Start once in stable EditMode. If the reply is lost, observe the
original scanId; do not create a replacement scan or wrap the start in a retrying Task.
Compilation/Domain Reload interrupts a scan; reconnect, polling and paging do not
resume or replay it. A Server restart does not restore an active queue.

Report execution outcome, finding severity, scan coverage, cleanup and report
verification separately. A completed scan may contain errors in assets; an incomplete
scan never establishes that the whole target is healthy. Cancel acceptance is not
verified resource release. Only read terminal result snapshots and retain their
identity while following continuation tokens.

Use `upilot-diagnostics` for connection/compilation failures and `upilot-setup` for
package or integration maintenance. Read `references/safety.md` and
`references/workflows.md` when those operations are needed; a read-only audit does
not itself request a service restart, package update or asset repair.
