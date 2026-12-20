# AssetProbe resource operations

Read the common contract and inspect `unity_assetprobe_operations_catalog` before
choosing an adapter. Registration, optional-package support, plugin enablement and
current admission are different facts. The catalog is authoritative for installed
operation IDs/versions, parameter schemas, effects and preview coverage. One plugin
switch covers analysis, editing and execution; no extra product permission toggle
is required. A query or page navigation never starts a write.

## Preview, apply and observe

1. Confirm the exact project, stable EditMode and explicit asset/object scope. Take
   `expectedServerLifecycleId` from `unity_mcp_status.bootstrapReceipt.serverLifecycleId`.
2. Generate a new `requestId`; call the typed `unity_assetprobe_<family>_preview`
   tool with explicit parameters. For Sprite use `unity_assetprobe_sprite_replace_preview`.
   GUID plus decimal-string local file ID identifies subassets; a GUID alone does not.
3. Observe the original request/task with `unity_assetprobe_operation_status` and
   paged `unity_assetprobe_operation_results`. Check complete coverage, direct writes,
   inherited effects, blocked rows and actual write paths. A blocked or incomplete
   preview cannot be applied. `selectedItemIds=null` selects all; an empty array
   selects none. Changing selection requires a new preview.
   A terminal `no_op` means the accepted preview found no selected changes (for
   example, identical source/target, zero matches, or already-matching values).
   It has no executable `planId/token`: retain the original result, verify its
   coverage and cleanup, and finish without calling Apply. Do not invent a token,
   retry the preview to obtain one, or count the no-op as a saved/verified write.
4. For an executable preview, submit the returned `planId/token` once through `unity_assetprobe_operation_apply`,
   or the dedicated `unity_assetprobe_sprite_replace_apply` for a Sprite plan.
   Use a new apply request ID and the original service lifetime. A token freezes scope;
   it is not another conversational approval. Do not submit an already consumed plan.
5. Observe that original task to its terminal result and resource cleanup. The task
   records saved/verified work separately from uncertain effects. For an operation use
   `unity_assetprobe_operation_cancel(taskIdOrRequestId=...)` with its original ID.
   Scan cancellation uses the scan's own route and identity. Cancellation stops
   subsequent business work. Check the original status, saved effects and cleanup
   after any in-flight Unity API returns.

Defaults are a 120-second preview, 300-second plan lifetime, 600-second apply, 20,000
result items and pages of 100 (maximum 500). Polling never extends deadlines. The
4ms cooperative slice is a scheduling target, not a bound on indivisible Unity calls.
All executable plans live only in the current Editor domain. Reload interrupts them;
old logs cannot recreate an operation. A local window does not require the MCP Server.

## Type-specific boundaries

| Operation family | Required boundary |
| --- | --- |
| Sprite / typed reference replacement | Original GUID/fileId mapping applied once; A→B and B→C must not cascade A to C. Prefab ownership, nested instances and existing overrides remain explicit. |
| Prefab fields / Collider | Change only selected fields; invalid Tag/Layer or duplicate names fail. A Prefab root name follows its asset filename: use asset move/rename for that change. Explicit child naming is supported. Collider editing shares the same operation admission. |
| Property override | Apply and Revert are distinct actions, naming exact properties and the actual source file. Never substitute Apply All/Revert All. |
| Missing reference | Provide a concrete object/property assignment or verified missing identity. Never infer a missing reference from ordinary null or guess by similar names. |
| Missing Script | Explicit objects and lost serialized-content evidence; removal is not script rebinding. Never edit `m_Script` as a generic reference repair. |
| Texture / Model Importer | Typed change masks only. Retain unselected fields/platforms. Clearing a platform override is separate. One normal reimport and normal readback, never a failure reimport. Report changed subresource identities. |
| Scene fields / reference replacement / components | Explicit objects in saved, loaded scenes; never expand the selection to a subtree. Reference mappings use original values once and preserve unrelated fields. Native Undo for memory changes; saving named scenes is a separate operation. Reject implicit dependent component changes and referenced-component removal. |
| Animation / Selectable | Standalone AnimationClip object-reference Sprite curves preserve key times; Selectable edits only named SpriteState fields. |
| Tilemap | Explicit saved-scene Tilemap/cells and Tile references; leave shared Tile assets and unselected cells unchanged. Memory Undo, no automatic scene save. |
| Create / copy / move | Explicit template/version and destination paths; reject conflicts, preserve move GUIDs and give copies new GUIDs. Copy preserves source bytes and references, replacing only the frozen GUID in meta; importer transformations fail verification without repairing outputs. Empty Prefab names must match destination filenames. Any cycle staging paths must appear in the preview. |
| Delete | Explicit frozen set; known direct references from outside that set block apply. Dynamic/string/Resources/Addressables coverage remains unknown. |
| Reimport / Atlas / project actions | Execute only registered operations with exact targets and typed parameters. An action without dry-run has parameter preflight only, not an invented output diff. |

An explicitly selected first Sprite assignment may initialize the SpriteRenderer's
internal `m_WasSpriteAssigned` flag. The preview declares that bound false-to-true
effect and verification requires that exact transition; size and other unselected
fields remain unchanged. This is not permission to ignore arbitrary field changes.
Model material/animation settings may add or remove corresponding generated
subassets. Verification correlates their actual identities with the used-file-ID
table and preserves all other output identities, including Mesh identities.

The public registry can accept project-owned typed templates, field providers and
actions. It does not enumerate MenuItems or arbitrary reflection methods as actions.
Inspect each action's registered ID/version, input/output scopes, execution budget,
supported mode, declared effects, import/compile/external-call flags, cancellation
and normal verification contract. Its budget only tightens the accepted operation's
original deadline. Unsupported capability is not an authorization problem.

## Failure handling

The first failure stops later business steps, returns an error, prints a visible red
Console Error/Exception and records the failure with operation/task, path/object/field,
stage, original exception/stack and completed/unfinished counts. A thrown save may
already have changed the file. Report that uncertainty without extra effect probes.

Do not retry, continue remaining items, roll back, compensate, create asset/meta
backups, save retry state or reconstruct work from logs. Only release this task's
temporary Prefabs, workers, subscriptions and progress resources. A cleanup failure
must preserve the original error and actual resource occupancy, without cleanup loops.
The user handles the assets and starts again from a fresh preview of current contents.

## Flow recipes and navigation

The AssetProbe recipe page builds ordinary Flow plans and uses the existing Flow
validation, admission, start, status, cancellation and report tools. Read
`upilot-flow` before authoring or running them. The built-in recipes combine Sprite
replacement with explicit verification/report, or Texture Importer changes with
their one normal import and a separate subresource verification/report step.

Each Step executes once and observes its original child operation. The live parent
Flow authorization is never a wire run ID or serialized token; child deadlines do
not exceed the original parent budget. Failure ends subsequent business steps;
Finally releases technical resources only. Reports link the parent run and child IDs.
For a `no_op`, the built-in recipe binds the original preview task to the same live
parent and frozen parameters. Its apply Step retains that receipt without dispatching
a child Apply. Sprite verification also retains the original no-op receipt; the
Texture recipe still performs its separate read-only subasset verification. Reports
keep the no-op operation outcome separate from verification evidence and do not claim
a write. An empty token or caller-provided no-op flag alone is not evidence, and
stale or foreign preview receipts fail.

Project/workbench/exact-reference audit entries open the Sprite page with prefilled
targets. Missing and Prefab override audit entries prefill concrete object/property
candidates for a new preview; they never turn an old report into an executable plan
or silently include a source Prefab outside the selected scope. Result pages provide
target navigation and the configured failure-log location, without recreating work.
UGUILayout offers cross-Prefab Sprite replacement and UI-property tracing
navigation only. Its active document ownership blocks competing file edits. UI
tracing itself belongs to `upilot-tracer`, independently of AssetProbe.
