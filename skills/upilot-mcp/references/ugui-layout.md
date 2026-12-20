# UGUI Layout

UGUI Layout (`ugui-layout`) is an optional, independent Editor assembly and window. The UPilot adapter is a separate assembly. UGUI is required; TextMeshPro support is separately constrained. Query `unity_ugui_catalog` before choosing operations. Enabling the plugin does not start the MCP Server or edit objects.

## Inspect, preview, apply

New UGUI tools take one structured `request`; use their actual discovered schema. Inspect explicit target identities with `unity_ugui_inspect`. Call `unity_ugui_preview` for a concrete operation and examine changes and warnings before `unity_ugui_apply` with the original `planId`, `token`, fixed UUID and expected Server lifetime.

Plans freeze target identities, document/domain context, relevant geometry, component state and source fingerprints. Undo, scene/stage changes, target removal, import, external edits or expiry can invalidate a preview. Do not recreate the selection implicitly or reuse an old token after invalidation. A lost Apply response is observed through the original request status, not resubmitted with a new UUID.

Alignment and distribution use all four corners in an explicit reference space. Equal center spacing and equal edge gaps differ. Rect-size matching and projected visual-size matching also differ. Preserve the requested resize anchor and distinguish stretch anchors, pivots and z. Driven, singular, non-coplanar or unsafe hierarchy operations are explicitly rejected rather than partially applied without notice.

Final reversible object edits run within one main-thread turn and one appropriate Undo group. Preparation may span frames. File saves, PNG outputs and shared reference-image configuration have separate backup/readback semantics and are not covered by a universal Unity Undo promise.

## Prefab documents and references

Use document query/preview/apply for creation, open, arrangement, reload, save, save-as and close. Keep Prefab Stage, nested instances and Variants distinct. `persistencePolicy=respectStage` respects the actual Auto Save policy and acknowledges possible persistence; `editOnly` rejects Auto Save on. Never silently switch that policy or claim an edit cannot save while Auto Save is enabled.

Document close/reload requires an explicit save/discard/cancel choice for dirty work. Preserve original GUID/path/hash identities. File conflicts or unverifiable readback preserve uncertainty; do not automatically overwrite or retry. Save-as uses a separate document result and does not unpack user scene instances.

Reference query/preview/apply handles bounded images, positioning, opacity, ordering, visibility and locking. Imported images and preview textures belong to the plugin session. Close/disable releases only its own temporary resources; source files remain untouched.

`reference.import` creates a real Sprite asset and Image at the explicit destination. Inspect the asset path, overwrite choice, original bytes and backup before applying; file persistence and the created object's Undo have separate results. Image fitting and native pixel sizing remain explicit choices.

## PNG and explicit PlayMode carryback

PNG start/status/cancel use an explicit target and bounded resolution. Keep the original request, output hashes, dimensions and cleanup evidence. Supported Canvas mode and rendering pipeline combinations require actual visual evidence; successful file creation alone is not visual acceptance.

Record a runtime baseline explicitly in EditMode, then enter PlayMode through supported mode controls. Capture the supported patch explicitly. Leaving PlayMode never writes it back automatically. Use `runtime.apply` preview/apply after returning to EditMode; reject missing identities, changed baselines and unsupported object changes.

## Flow

In EditMode with Layout enabled, use `upilot.ugui.resolve_targets` with exactly
one of `scenePath`, `sceneGuid`, `sceneHandle` and 1–200 unique `hierarchyPaths`
such as `["Canvas/Left", "Canvas/Right"]`. Each path must resolve to one
RectTransform in the same loaded scene. Bind the ordered `/targetIds` output to
the preview's `targets`. A single path also publishes `/targetId`. A fixture
that already owns the layout IDs can instead return `System.String[]` through
`upilot.method_call` and bind `/stringArrayValue`. Do not cache IDs across runs.

Discover `upilot.ugui.preview`, `upilot.ugui.apply`, `upilot.ugui.assert_rect` and `upilot.ugui.capture` from the actual compiled catalog. Bind preview outputs into the Apply occurrence; each occurrence obtains its own authorization. Capture retains the original deadline and separate native, preview-scene and worker cleanup evidence. Validate the complete plan and let the existing executor own cancellation, Finally and cleanup. Do not call callbacks separately or use a second task owner.
