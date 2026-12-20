# UPilot Tracer

UPilot Tracer (`UPilot 追踪器`) is an optional diagnostic feature for observing selected Unity lifecycle, object, Transform, and component calls. In a UPilot context, `Tracer`, `追踪器`, and `the tracer` all refer to this feature. MonoHook is the internal implementation technology or a preserved compatibility identifier, not a separate user-facing feature name. Manual management is the primary workflow; MCP tools are an auxiliary interface.

## Manual Workflow

- Open `UPilot > 追踪器`.
- Trace points, stack capture, and Console output all default to disabled.
- Select only the points needed for the current investigation, then apply the configuration explicitly.
- Physical Hooks are technical replacements; the default per-point execution mode is `PassThrough`, so built-in Providers must call the original method unchanged. `Intercept` is a separate opt-in mode and is available only when a Provider declares support; tracing-path failures are swallowed and counted rather than propagated to the business call.
- `自动注入追踪点位` is independent from manual `应用` and defaults to disabled. Domain Reload and PlayMode are retained as subordinate timing switches; neither can inject while the master switch is off. Turning the master switch off preserves those timing choices and cancels pending PlayMode injection.
- Keep high-frequency points such as `Update` and Transform setters bounded. Prefer `SelectedPoints` stack capture for focused diagnosis; use `AllEnabledPoints` only with a narrow enabled point set and effective filters.
- The window's `输出到 Console` switch emits formatted `[UPilot][Trace]` logs and has its own rate limit. This switch is not currently exposed through the MCP configure tool.
- Target filters can combine object source/type, GameObject name, hierarchy/parent/ancestor/root/direct-child, scene/resource path, Layer/Tag (equals/wildcard/regex), Active/enabled, required-component enabled state, Prefab state/source path, selection, point/method/phase/event source, EditMode/PlayMode, object InstanceID/GlobalObjectId, and value-change conditions. Conditions inside one rule are AND; include rules are OR; exclude rules have priority.
- Optional global/per-object event limits and duplicate suppression are disabled by default; use them only after filtering and report their dropped counters separately from filter rejections.
- `unity_monohook_tracing_status` reports the per-object and duplicate-suppression settings and separate dropped counters. Configure them only with the explicit `updatePerObjectRateLimit` / `updateDuplicateSuppression` flags.
- Use the built-in `场景业务对象`, `当前选中及子树`, or `排除 Editor 临时对象` profiles for common noise control. Target name and hierarchy filters suppress recording before stack capture and Console output, but do not necessarily reduce the physical Hook cost; type-only lifecycle filters may reduce installation candidates.
- One global profile is the default for every trace point. Per-point overrides are optional and disabled by default; an empty override inherits the global profile. `__none__` or a disabled effective profile means no target filtering.
- Configure stack capture explicitly with `setStackTraceCaptureMode` and `stackTraceCaptureMode` (`Disabled`, `SelectedPoints`, or `AllEnabledPoints`). In `SelectedPoints` mode, update selections with `pointIds`, `updatePointStackTraceSelection`, and `captureStackTrace`.
- Configure point filter overrides explicitly with `updatePointFilterOverridesEnabled` / `pointFilterOverridesEnabled`, then use `pointIds`, `updatePointFilterProfile`, and `pointFilterProfileId`. Do not infer point-level semantics from global fields.

## MCP Workflow

Use these tools when Tracer inspection or configuration is needed for the current task,
without a separate user request or confirmation. An explicit read-only or no-tracing
restriction still limits work to queries. The user need not name MCP as the interface:

- `unity_monohook_tracing_status`: read the saved point configuration, effective/installed state, support diagnostics, event counters, and lifecycle installation details (type/method/trampoline counts plus target entries).
- `unity_monohook_tracing_configure`: update selected point states, stack capture mode/selection, global filtering and optional point overrides, per-object rate limits, duplicate suppression, the automatic-injection master switch (`updateAutoInjectEnabled` / `autoInjectEnabled`), or the tracer master switch. Set `updatePointEnabled=true` only when `pointIds` should also change enabled state. `apply` defaults to `false`, so this is a persistent write, not a dry run: it saves configuration without installing or uninstalling hooks.
- `unity_monohook_tracing_events`: read recent tracing events. `consume=false` (default) snapshots the buffer; `consume=true` dequeues evidence shared with other observers. Never consume for a read-only request or replay an uncertain consuming read. For a task wrapper use `retryCount=0`: retry classification is tool-wide.

The public MCP configure schema does not expose per-point `executionMode`, the
automatic-injection Domain Reload/PlayMode timing choices, or Console output.
Those window/internal-Bridge capabilities are not extra MCP arguments. Do not
send `updateExecutionMode`, `executionMode`, `updateAutoApplyOnPlayMode` or
`autoApplyOnPlayMode` through the public tool, or bypass its boundary with an
internal Bridge call. Use the window when a task-relevant configuration change has no supported MCP route; report that the public tool cannot perform it.

For a temporary diagnostic session:

Read-only example (does not consume evidence or change configuration):

<!-- mcp-example: unity_monohook_tracing_events -->
```json
{"maxCount":10,"consume":false}
```

For example, changing only stack capture mode without applying hooks uses this
public request shape (within the authorized configuration task):

<!-- mcp-example: unity_monohook_tracing_configure -->
```json
{"setStackTraceCaptureMode":true,"stackTraceCaptureMode":"Disabled","apply":false}
```

1. Query status and retain every field the session will change: master/auto-inject switches, selected points' enablement and stack selections, stack capture mode, global profile ID, point-override enablement and per-point profile IDs, per-object rate-limit enablement/limit, and duplicate-suppression enablement/window. If replacing profiles, retain the complete original `filterProfiles` collection, not just its selected ID. Record installed/effective state separately from saved configuration.
2. Save the narrow configuration with `apply=false`, then read status to verify the changed saved fields. This is not proof that hooks were installed.
3. Use `apply=true` when hook installation is needed for the current task, under standing authorization and effective runtime grants; do not ask the user again.
4. Read a bounded event count and stop when enough evidence is collected.
5. Restore only the fields changed by this session, using their explicit update flags and original values; restore the full profile collection when it was replaced. Read back saved fields. If this session applied hooks, restore through `apply=true` within that temporary-session scope, then verify installed/support details separately. Saving baseline settings alone does not restore a pre-existing difference between saved and installed state: report that difference and any unverified restoration rather than claiming exact recovery. Preserve unrelated concurrent edits; do not overwrite a changed baseline blindly.

When diagnosing a noisy point, narrow in this order: object source/type → hierarchy/name → point/method/phase → value condition. Use filter statistics and the last rejection reason before widening the scope.

Do not enable, apply, auto-restore, or consume events merely because the tools are available. Respect `Unsupported` diagnostics and the returned `nextAction`; do not bypass them with Native, InternalCall, injected, reflection-eval, or other lower-level hook fallbacks.

UPilot Tracer Console output is different from `unity_console_capture_*`: the tracer decides whether trace events are emitted to the Unity Console, while persistent Console capture records Console messages that already exist. Enabling capture does not enable tracer Console output.

## Resource And Editor Pipeline Points

Resource import, loading, scene, AssetBundle, compilation, reload and BuildPlayer
points are opt-in and default to disabled. Their Providers guarantee `PassThrough`
and do not support business `Intercept`. The catalog is a set of candidate managed
entrances, not proof that every entrance is supported or installed in this Unity
version. Inspect per-method coverage entries and explicit skipped/unsupported
reasons; never bypass the existing managed-body/signature/ownership safety gate.

| Area | Point IDs |
| --- | --- |
| Import callbacks | `assetImport.callbacks`, `assetImport.allAssets`, `assetImport.scriptedImporter` |
| Import requests/batches | `assetImport.importAsset`, `assetImport.saveAndReimport`, `assetImport.refresh`, `assetImport.batch` |
| Resources | `resources.load`, `resources.loadAll`, `resources.loadAsync`, `resources.unloadAsset`, `resources.unloadUnusedAssets` |
| Scene requests | `scene.load`, `scene.loadAsync`, `scene.unloadAsync` |
| Scene facts | `scene.loaded`, `scene.unloaded`, `scene.activeChanged` |
| Bundle creation | `assetBundle.loadFromFile`, `assetBundle.loadFromFileAsync`, `assetBundle.loadFromMemory`, `assetBundle.loadFromMemoryAsync`, `assetBundle.loadFromStream`, `assetBundle.loadFromStreamAsync` |
| Bundle assets/release | `assetBundle.loadAsset`, `assetBundle.loadAssetAsync`, `assetBundle.unload`, `assetBundle.unloadAsync` |
| Editor pipeline | `editor.compilation`, `editor.assemblyReload`, `editor.buildPlayer` |

Use the existing status/configure/events tools. Save original settings before a
temporary session, choose narrow points/path filters and selected stack capture,
and apply only when needed by the task under standing authorization. `apply=false` saves settings without installation.
Read-only diagnosis never enables points, imports resources or triggers a build.

Status/events include `summary` over at most the latest 2048 buffered events, with
up to 20 hotspot rows, unique import request counts and nested import requests.
Observe window/path truncation and dropped counters. Durations include nested
calls, so rows cannot be summed as independent work. Batch/all-assets durations
are aggregate rows, not copied to every path; `maxPathCount` retains their breadth.
Full-JSON search in the
window examines the current buffer and displays at most 100 recent matches.

Import callback observations report the actual callback type/signature and resource
path. Static all-assets and batch observations retain separate imported/deleted/
moved/old-path arrays, their total `pathCount`, and `pathsTruncated`; records retain
at most 256 paths. Generic return-valued AssetPostprocessor dispatch is not covered.
ImportAsset details retain options names/numeric values. Batch details retain path
counts; `hasAddedAssetCount` and `hasDidDomainReload` distinguish actually supplied
added/bool arguments from unknown values, rather than inventing zero/false facts.
ScriptedImporter coverage includes only loaded actual overrides passing safety
checks. Refresh may be Unsupported when its version-specific entrances are
InternalCall or too short; do not substitute a native hook.

`spanId/parentSpanId` describe actual same-thread nesting. Import `requestId` is
shared only for verified same-path SaveAndReimport-to-ImportAsset forwarding;
reentrant or repeated same-path requests remain separate. `batchId` identifies an
observed import batch, not an UPilot WriteBatch. Do not infer cross-thread/process
or later batch causality from path equality or close timestamps. Official scene
and compile events remain unattributed unless an authoritative identity exists.

Loading records summarize resource keys, requested types, scene parameters and
Bundle arguments. Resource/Bundle keys are not AssetDatabase paths. Memory records
contain lengths, not bytes; Stream records contain type/parameters without reads,
seeks or custom ToString calls. Inspect coverage gaps for validation that occurs
before a managed funnel and for overload/version limitations.

`durationMilliseconds` measures the observed managed invocation. Async request
return and `AsyncOperation.completed` are separate observations sharing a span;
`asyncDurationMilliseconds` measures the interval to completion observation.
`completed_observed` does not prove successful loading. Never read request `.asset`
or `.assetBundle` to enrich a trace, wait/poll for completion, or modify activation
or priority. Uninstall/disable stops observation without cancelling the engine job.

`editor.compilation` observes all five public compilation/assembly events and the
compile owner's immutable committed projection. `compiler_finished` can remain
nonterminal and unverified. `compileOperationId/reloadId` come from that owner;
its requestId/writeBatchId stay in details rather than tracer request/batch fields.
Assembly and reload event gaps are **observation intervals**, stored in details as
`observedIntervalMilliseconds/intervalKnown`, not actual compiler duration.
Assembly completion retains up to 64 diagnostics with type/message/file/line/column,
the total `diagnosticCount` and `diagnosticsTruncated`. Messages/files are bounded
to 4096/1024 characters with separate truncation flags; aggregate error/warning
counts still cover the entire supplied diagnostic list.
Reload
only completes an already accepted boundary once in the same process/new domain;
it does not restore Providers or bypass automatic injection settings.

BuildPlayer records the actual BuildReport result. Failed, cancelled, exception
and missing/unknown reports must not become success. Summary data is bounded to
64 steps, 4 messages per step and 256 characters per message, with truncation
reported. Observing BuildPlayer is not authorization to start or retry a build.

## Import Worker Coverage

Main Editor installation does not prove Worker coverage. Applied import points
use project-local bounded JSONL and installation receipts under `.upilot/tracing`;
only normally initialized Workers with matching project/process application and
the existing automatic-injection master plus Domain Reload timing gate may install
the selected PassThrough Providers. Do not start/restart Workers for diagnosis.
The current capture accepts at most 32 Worker-domain writers; a Worker event file
is capped at 4 MiB and the main Editor Pump reads at most 256 KiB per tick.
Saturation is an explicit coverage gap, not evidence of complete collection.
Default-off tracing creates no new Worker capture. Manual application does not
grant permission to restore Hooks in a later domain.

Changed point/stack configuration creates a new application receipt. Existing
Workers do not hot-reload it; they stop using an unmatched old receipt and require
normal new-domain/process initialization. Never force a Domain Reload to hide this
gap. A Worker's local stack cannot reconstruct the main Editor's API request stack.

Read the Worker DTO in status/events: `coverage`, `processScope`,
`confirmedWorkers`, `processes`, `sourceDropped`, `readFailures` and
`earliestEventsCovered`. `partial` covers confirmed sources only; unknown Workers
and events before installation remain uncovered even when events are available.
Preserve source process/domain/thread identities and dropped/failure counters.
No events is not evidence that no import occurred. Full source-side semantics are
documented in [resource diagnostics](resource-diagnostics.md).
