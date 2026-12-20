# Rendering Diagnostics

Rendering Diagnostics (`rendering-diagnostics`) is a separately compiled optional plugin with its own window and enable flag. Its reusable facts assembly has no dependency on AssetProbe or its enable flag. Query `unity_rendering_capabilities` before use.

## Single-frame UI measurements

Check `unity_rendering_capabilities.frameDebugger` and the plugin's enabled state. Use one local Editor target and avoid concurrent Profiler recording. Only start when you may pause the Editor. The six tools take a structured `request`. Use a fresh UUID in D format as `requestId` and retain it for the entire session.

1. Start with `unity_frame_debugger_start` and `expectedServerLifecycleId` from the live bootstrap receipt. Default timeout is 120 seconds (5–600). Do not take over an already enabled debugger. A background Editor may need explicit `unity_editor_focus` before it renders.
2. Poll `unity_frame_debugger_status` for `ready`. Preserve `snapshotId`. Read `unity_frame_debugger_events` with optional exact `eventType` and path substring `eventPath`. Use `nextOffset` until -1, retaining `expectedSnapshotId`, `queryKey` and filters. Mesh event count and draw calls are separate measurements.
3. Pass the original zero-based `eventIndex` and `expectedSnapshotId` to `unity_frame_debugger_select`. Wait for ready and the same selected index. Use the same pair with `unity_frame_debugger_details`. Ignore numeric fields unless `detailsAvailable=true`. A mismatch or stale frame must not be attributed to another event.
4. Send the session's `instanceId`, `domainGeneration` and `fullTypeName` to `unity_snapshot_capture` as an editorWindow target with `requireContentRect=true`. Keep strict verified pixels. Inspect the original snapshot's diagnostics, image provenance, hash and cleanup. A wait window expiring does not terminate the job.
5. Always call `unity_frame_debugger_stop` for the original request in cleanup, including after errors. Verify `cleanup=verified` and the previous pause state before changing workloads. Observe uncertain starts with status, never retry them automatically.

## Read-only scene and asset diagnostics

Use `unity_rendering_scan` with one structured `request`, a fixed UUID, the original Server lifetime and an explicit scope. Selected roots/cameras must use exact identities; never substitute a same-named object after deletion or reload. Scans are incremental observations and do not claim all objects were read at one instant.

Observe the same request with `unity_rendering_status`, then read `unity_rendering_results` or `unity_rendering_details`. Later pages retain `expectedSnapshotId`, `queryKey`, kind, filter and object key. Export the frozen scan through `unity_rendering_export` and observe its original export request.

Keep three evidence categories distinct:

- Facts: shared Mesh/Material metadata, topology, submeshes, transforms, layers and available renderer settings.
- Inferences: batching candidates and known restrictions, bounds/frustum intersections and version-specific pipeline rules.
- Measurements: original Profiler captures and explicit sample environments.

A batching candidate is not a measured batch. Frustum intersection does not prove visibility, occlusion, actual drawing or GPU cost. Missing markers/settings remain unavailable/unknown, never zero. Diagnostic scans never call `renderer.material`/`mesh` to clone resources or change `Renderer.enabled`.

## Overlay and isolated experiments

An Overlay requires an explicit SceneView window identity, original domain ID and original scan. Start/status/stop act on one bounded owned lease; they do not replace global Gizmos state or another window's Overlay.

`unity_rendering_sample_start` requires an explicitly established unpaused PlayMode. The baseline/static/instancing samples create and clean up their own scene, root, Meshes, Materials, camera and output resources. Static batching applies only to that owned root. Do not run them against a production root or silently change rendering pipelines.

The sample reuses the existing Profiler owner. Explicitly select currently available markers; keep selected/unavailable/suppressed lists and units. Preserve every original capture ID. Reporting may continue after sampling; `reportWorkerPending` means report completion remains pending. Cleanup and report verification are separate evidence.

Use `unity_rendering_sample_compare` for two completed original sample IDs. Environment, geometry, counts, quality, source, rounds, marker sets and units must match before presenting deltas. A compatible comparison still does not prove external workload and observer effects were controlled.

`unity_rendering_evidence_associate` attaches verified original sample capture references to a frozen scan's export. Measurements remain a separate section describing the sample environment, not measured GPU costs of scanned objects. The GUI can generate a reviewable Flow plan for the three sample variants.

## Flow and outputs

Discover `upilot.rendering.scan`, `upilot.rendering.assert`, `upilot.rendering.overlay`, `upilot.rendering.sample`, `upilot.rendering.compare` and `upilot.rendering.associate` from the compiled catalog. Compare and associate completed samples before a Domain Reload; compact historical receipts retain report identities but do not restore the full live comparison model. Use complete validated plans with explicit mode steps and Finally. The original Flow occurrence authorizes plugin work; a fabricated parent ID cannot bypass host busy state.

Rendering reports use `Logs/UPilot/Reports/RenderingDiagnostics`, while Profiler evidence keeps its existing output owner. Cancel/disable requests do not prove physical release. Keep unverified resources and original deadlines visible; never restart a sample just because the reply or report is missing.
