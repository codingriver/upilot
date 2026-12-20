# UGUI Layout

UGUI Layout is an optional, default-disabled Editor plugin. Enable it in UPilot's
Plugins settings and save, then open **UPilot → UGUI Layout**. Opening the
window does not start the MCP Server. `UPILOT_DISABLE_UGUI_LAYOUT` excludes the
feature and its optional integration, Flow, TMP and test assemblies. The main
assembly requires `com.unity.ugui`; TMP is discovered by its separate adapter.

This implementation was independently written against public Unity APIs and the
approved migration contract. It contains no copied UGUI-Editor or BetterList
source from UnityFramework, whose distribution license was not established.

## Editing

Select explicit RectTransforms and preview an operation. The returned plan
freezes targets, parameters, geometry, hierarchy, components, relevant prefab
hashes and Stage Auto Save state for five minutes. Apply uses its plan ID and
token; a UUID request is never applied twice. Changes use one synchronous Undo
group and verify changed geometry before returning `edited=verified`. A failed
verification rolls back only that group and reports the observed rollback result.

Supported tools include four-corner AABB alignment, center/equal-gap/fixed-gap
distribution, local rectangle resizing with pivot/min/center/max preservation,
reference-space movement, sibling ordering, activation, grouping, safe ungrouping,
seven built-in widget factories, connected prefab instantiation, optional TMP
text, Image/Layout components, exact Sprite subresource assignment, names/paths/
JSON copying, conservative batch candidates and explicit complete permutations.
Nested selection defaults to rejection. Cross-parent work needs a Canvas or
explicit reference space. Singular/tilted transforms and driven geometry reject
rather than silently changing depth or fighting the driver.

Scene shortcuts are explicitly enabled in the window. Arrow keys act only with
SceneView focus and no text editor, Shift multiplies by ten; adjacent compatible
nudge operations merge only while the Undo group has not changed. Drag one Sprite
or UI prefab onto a selected RectTransform to preview a plane-projected creation.

`respectStage` is the default persistence policy. Auto Save can persist edits;
the edit transaction reports `saved=unverified` until a separate explicit save
has been verified. `editOnly` rejects an Auto Save Stage. The plugin never changes
the user's Auto Save toggle. Asset writes and Unity Undo are separate operations.

## Documents and references

Attach an existing root, create a Canvas, or open a prefab in modern Prefab Stage.
The library is explicitly refreshed and paged, rather than scanning on every GUI
event. Dirty-stage switches require `save`, `discard` or `cancel`. Normal Save As
from a connected instance uses an isolated copy and produces a plain Prefab;
Variant creation requires a connected base. A plain clone may invoke the normal
Unity Editor lifecycle callbacks of components on that document. Existing file
bytes are backed up before overwrite and a hash conflict rejects the operation.
Saving verifies asset load, GUID, hierarchy count, requested kind and file hash;
it is not a byte-for-byte semantic comparison of every third-party component.

Closing a document tab releases its reference textures and retains the native
Stage and user's scene objects. Reference images are editor-only overlays, with
position, size, rotation, label, opacity, lock, visibility, aspect-preserving fit,
recorded source pixel dimensions, native size and explicit
front/back order. An owned Mesh and Material draw the reference in the actual
document plane, including SceneView perspective; no business renderer is added.

PNG/JPEG headers are bounded before texture decoding: 4096×4096, 32 MiB per file,
eight references per document, 128 MiB session texture budget. Shared document
JSON resides in `.upilot/plugins/ugui-layout/documents/`; external paths remain in
project-scoped EditorPrefs. A changed source hash must be explicitly replaced.
The separate `reference.import` preview backs up an existing destination and its
importer metadata, imports a real Sprite and creates an Image in an Undo group.
Reference overlays never become hidden business components automatically.

## Capture and PlayMode

PNG export builds a data-only UGUI clone in an owned PreviewScene and calls
FastCapture with its original 30-second deadline. Built-in graphics, nested
Canvas, CanvasScaler, CanvasGroup, masks, layouts, persistent assets and optional
TMP are supported. Custom scripts and callbacks are excluded. Output contains
the original request ID, pixel dimensions, file paths, SHA-256 hashes and cleanup
result. Scene disposal and FastCapture cleanup are observed separately. A domain
interruption retains a non-replayable receipt; unknown native cleanup quarantines
new work for that Editor session instead of claiming release.

Capture receipts also retain source/root scale, source and clone rectangles,
framing bounds and up to 64 nodes of root-space geometry before/after capture.
`geometryTruncated` explicitly identifies incomplete node coverage. Framing fits
the full rectangle hierarchy, including the root; it does not crop to opaque
pixels. Screen-space Canvas dimensions are Unity's effective viewport dimensions,
so the same child dimensions can occupy different fractions of an export from a
WorldSpace root. Root pose/scale is normalized only on the owned clone.

PlayMode changes require a baseline of saved, persistently identified source
objects before entering PlayMode. Explicit capture records RectTransform, active,
Graphic color/raycast, legacy Text and persistent Sprite fields plus supported
creation/deletion/reparenting. Returning to EditMode only makes a patch reviewable;
it never applies or saves it. Source changes reject the patch. Unsupported new
component graphs, unknown deletions, unsaved source identities, TMP field patches
and arbitrary business-component data are rejected. This is an explicit whitelist,
not a generic runtime-state serializer.

## Contracts and validation

MCP families are `ugui.layout.*`, `ugui.document.*`, `ugui.reference.*`,
`ugui.runtime_patch.*` and `ugui.capture.*`. Preview/apply use typed DTOs and route
family checks. Optional Flow Steps `upilot.ugui.preview`, `upilot.ugui.apply` and
`upilot.ugui.assert_rect` and `upilot.ugui.capture` call the same service under an authenticated current Flow
owner; they do not loop through public MCP routes or change Editor modes.

Targeted tests live in `Tests~/UPilot.Tests/Tests/Editor/UGUILayout`. Geometry and
transaction fixtures cover rotations/negative scale, anchors/depth, gap rules,
singularity, image-header bounds, identities, stale plans, idempotency, resize
preservation, Undo and seven widgets. The Document fixture exercises native Stage
Auto Save, explicit save/backup/readback and plain Prefab/Variant identity. A real
PlayMode test crosses Domain Reload and explicitly captures/reviews/applies a
patch. The test-only Flow Step `test.ugui.capture_canvases` accepts an
`outputDirectory` and checks three Canvas modes, nested Canvas, mask, legacy font,
PNG dimensions/color/transparency/hash and owned resource release through the
actual Flow/FastCapture owners. Use a 120-second Step budget for that acceptance.
These fixtures must actually run before reporting their coverage; they do not
establish arbitrary custom graphics or cross-pipeline pixel parity.

## Executed acceptance — 2026-12-02

The canonical project was `Tests~/UPilotTest`, Unity `6000.4.0f1` on Windows/DX12,
with the project's URP 17.x configuration. The manifest requests 17.6.0 while the
lock records 17.4.0; this record does not assert an exact 17.6.0 runtime matrix.
Local observations below are under
`Tests~/UPilotTest/Logs/upilot/Reports/Acceptance/Observations/`.

| Evidence | Observed result |
| --- | --- |
| Final compile, WriteBatch `wb-2b185c2b-922d-4ffe-b7ea-2a5a5f56c2ca`, operation `b62bc8f6fca3422cb578517bdf0b45b8` | Completed, persisted error verification, 0 compile errors. Correlation is retained in `three-plugins-ugui-flow-status-05.json`. |
| Native document/transaction/wire regression, run `64b5bd7a-8b1d-4554-9bbe-1f75b7597a9e` | 14 selected UGUI leaves passed; cleanup completed. `three-plugins-native-full-02.json`. |
| Actual PlayMode/domain-reload patch test, run `0bbd7ad6-aec3-4519-bd8d-caeed1680dbe` | UGUI leaf passed, including explicit capture, return, review and apply; cleanup completed. `three-plugins-native-full-04.json`. |
| Component create/reuse/Undo regression, run `fbfcc8d1-87c8-4115-9d75-fab779c1f9bd` | UGUI leaf passed; cleanup completed. `three-plugins-native-full-05.json`. |
| Three-Canvas Flow, operation `op-e5f164e9-fc9b-44e7-9b42-11db1111cfc2`, suite `38ed62c5b583451bbff69c71aee33615` | Succeeded; `verifiedCanvasModes=3`, `resourcesReleased=true`, cleanup Verified, no pending worker or unresolved resources, report Written. `three-plugins-ugui-flow-status-05.json`. |
| Final live MCP catalog | Concrete payload, `compiled=true`, `enabled=false`, `busy=false`, `reason=PluginDisabled`, restoring the initial disabled state. `three-plugins-ugui-final-catalog-02.json`. |

The native rows are separate targeted runs, not one final full-suite run. Earlier
failed attempts remain in their original reports; they are not counted as passes.
The final Flow report is under `Logs/upilot/Flow/Runs/Flow-2026-12-02_17-01-36/`
and includes all three `captureEvidenceJson` receipts. Each receipt has five
untruncated nodes: root, Mask, Image, nested Canvas and legacy Text. Source-space
and clone-space rectangles match within 0.01; source geometry, scale, root pose,
Canvas modes and the checked Mask/Text/Image properties remain unchanged.
Native capture and owned PreviewScene cleanup are independently `verified`.

All final PNGs are 256×256 and reside under
`Logs/upilot/Reports/UGUILayout/Acceptance/` in the canonical project:

| Mode and request ID (filename suffix) | Source/clone/frame size | Re-read file SHA-256 |
| --- | --- | --- |
| ScreenSpaceOverlay — `3ddce04e-c59b-4d05-a95e-1f8ddb8de3af` | 900×600 | `14235627d196fc580a7fb0f67bf5d3f158de67b54b5b12e9601c9d9a3bcda085` |
| ScreenSpaceCamera — `c26737dc-e7fc-42fc-a8c2-27d194571115` | 900×600 | `14235627d196fc580a7fb0f67bf5d3f158de67b54b5b12e9601c9d9a3bcda085` |
| WorldSpace — `fbe21e3b-b347-4b37-94a4-46a5576c053d` | 256×256 | `8d26dc964d4fac47ce6cd76580b309a7ac246cf6b900f97d282863f30e80b110` |

The 180-unit mask occupies approximately 52 output pixels in the first two
captures and 180 in WorldSpace, consistent with the recorded framing dimensions.
ScreenSpaceCamera's source scale is approximately 1/60; its clone is normalized
to scale 1 with child geometry preserved. The fixture initializes its source
root on the camera plane before freezing its pose, avoiding a native first-render
placement change being mistaken for a capture edit.

| Matrix boundary | Status |
| --- | --- |
| Unity 6.4, canonical URP 17.x project, three built-in Canvas modes, nested Canvas, Mask, legacy Text | Executed as above; PNG size/alpha/hash, normalized geometry and cleanup verified. |
| Unity 2022.3 compatibility endpoint | Unverified in this task: the existing hidden Editor could not be selected through supported UI APIs; no replacement process was launched. |
| Built-in/HDRP pipelines, other GPUs/platforms, custom graphics/shaders, TMP pixel fidelity | Not established by this run. Optional TMP catalog/assembly availability is not visual acceptance. |
| Domain interruption during native PNG capture | Non-replayable/quarantine behavior is implemented; this successful capture run does not establish interrupted-resource release. |
