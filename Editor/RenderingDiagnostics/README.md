# Rendering Diagnostics

Independent optional UPilot Editor plugin (`rendering-diagnostics`, `!UPILOT_DISABLE_RENDERING_DIAGNOSTICS`). It does not require AssetProbe. Enable it through UPilot's saved plugin preferences, then open **UPilot → Rendering Diagnostics**. Core only observes the extension contract; collection and rules live in the separate Rendering Facts assembly.

## Single-frame UI measurements

Check `unity_rendering_capabilities.frameDebugger` and the plugin's enabled state. Use one local Editor target and avoid concurrent Profiler recording. Only start when you may pause the Editor. The six tools take a structured `request`. Use a fresh UUID in D format as `requestId` and retain it for the entire session.

1. Start with `unity_frame_debugger_start` and `expectedServerLifecycleId` from the live bootstrap receipt. Default timeout is 120 seconds (5–600). Do not take over an already enabled debugger. A background Editor may need explicit `unity_editor_focus` before it renders.
2. Poll `unity_frame_debugger_status` for `ready`. Preserve `snapshotId`. Read `unity_frame_debugger_events` with optional exact `eventType` and path substring `eventPath`. Use `nextOffset` until -1, retaining `expectedSnapshotId`, `queryKey` and filters. Mesh event count and draw calls are separate measurements.
3. Pass the original zero-based `eventIndex` and `expectedSnapshotId` to `unity_frame_debugger_select`. Wait for ready and the same selected index. Use the same pair with `unity_frame_debugger_details`. Ignore numeric fields unless `detailsAvailable=true`. A mismatch or stale frame must not be attributed to another event.
4. Send the session's `instanceId`, `domainGeneration` and `fullTypeName` to `unity_snapshot_capture` as an editorWindow target with `requireContentRect=true`. Keep strict verified pixels. Inspect the original snapshot's diagnostics, image provenance, hash and cleanup. A wait window expiring does not terminate the job.
5. Always call `unity_frame_debugger_stop` for the original request in cleanup, including after errors. Verify `cleanup=verified` and the previous pause state before changing workloads. Observe uncertain starts with status, never retry them automatically.

## Evidence and scope

- **Fact**: shared Mesh/Material identities, mesh topology/index counts/vertex declarations/readability, renderer/static/lightmap/probe/sorting/LOD state, camera matrices and observation frame/time.
- **Inference**: conservative static/dynamic/instancing configuration groups, versioned blockers, explicit unknown shader/pass/SRP eligibility. Groups are never measured draw calls. Built-in dynamic vertex rejection is gated to Unity 2022.3 and 6000.x; other versions/pipelines remain unknown.
- **Measurement**: an explicit isolated baseline/static/instancing sample borrowing the existing Profiler owner, retaining each original capture ID, report reference, marker unit/statistics and cleanup outcome. Missing/suppressed counters stay explicit. Native observer cost remains unverified.

Scopes: CurrentScene, LoadedScenes, an explicit SelectedRoot identity, or an Assets folder. Camera selection is explicit and optional. Results are incremental unless collected in one editor slice; later-created objects do not enter frozen membership. Asset/project/hierarchy invalidation terminates with partial coverage. Prefabs load into Unity's isolated prefab contents and are released; custom Unity callbacks invoked by native prefab loading are outside the collector's control.

No `.mesh`/`.material` cloning, vertex-array reads, BakeMesh, user Renderer.enabled writes, static-flag edits or project-setting writes occur during collection. Native AssetDatabase scope preparation and prefab loading cannot be preempted: the 4 ms slice is a target, with original total deadline and result limits retained.

## Interfaces

MCP wire commands use `payload`, `schemaVersion=1`, UUID `requestId`; state-changing starts require matching expected/server service lifetimes. Wire callers cannot supply internal Flow authorization.

| Commands | Purpose |
|---|---|
| `rendering.capabilities` | Plugin/Provider/evidence boundaries and up to 128 discovered rendering markers; opens no recorder |
| `rendering.scan/status/results/details/cancel` | Original bounded read-only scan and frozen paged results |
| `rendering.overlay.start/status/stop` | Explicit SceneView lease, 5–300 seconds, historical Bounds/frustum only |
| `rendering.export/export.status` | Detached JSON to the managed rendering report tree; 15-second publication budget, exclusive temporary file and verified SHA-256 readback |
| `rendering.sample.start/status/cancel` | Explicit PlayMode-only owned scene, triangle/quad, baseline/static/instancing, original profiler receipts |
| `rendering.sample.compare` | Conditional aggregate comparison; incompatible environment/marker sets/units return reasons and no delta |
| `rendering.evidence.associate` | Explicitly associate a completed sample's verified original captures with a frozen scan; exports include a separate measurement section |

Scan defaults: 120 seconds (30–600), 10,000 candidates, 50,000 findings. Result pages have at most 500 rows and approximately 250 KiB. Subsequent offsets must carry the first page's `expectedSnapshotId` and `queryKey`, with identical kind/text/object filter. Querying never starts/restarts work. Export paths use the shared `Logs/UPilot/Reports/RenderingDiagnostics` output policy; clients cannot choose arbitrary paths.

Flow Steps: `upilot.rendering.scan`, `upilot.rendering.assert`, `upilot.rendering.sample`, `upilot.rendering.overlay`. They consume prepared occurrence arguments, validate the original executing Flow owner, retain the same task/deadline, and publish outputs only through the existing executor. No parallel runner or recorder is introduced. Sample Steps require explicit prior PlayMode entry.

The window's Overview, Mesh, Batching, Visibility, and Evidence & Samples tabs use frozen pages. Locate is an explicit identity-checked action; unresolved identities never fall back to names. SceneView selection is an explicit window list. Sample parameters can generate reviewable Flow JSON with explicit PlayMode entry and Finally exit, without executing it. Limits are frozen per accepted request; this implementation does not create extra project-wide policy settings.

AssetFolder renderer keys combine the scanned prefab document GUID and captured sibling/component occurrence path. Variant overrides and repeated nested instances keep separate facts; `sourceObjectKey` records upstream definition provenance separately and is empty when Unity reports no upstream source, such as a base prefab's own renderer. These positions are historical, not durable child identities. Locate explicitly pings the current scanned prefab document by GUID; it never substitutes the base source renderer or resolves a potentially reordered child. Mesh/material asset identities retain their normal GUID/local-file-ID contract.

## Samples and support

Samples default to 100 instances, 60 warm-up frames, 300 sample frames, 3 rounds and 120 total seconds. Upper bounds: 5,000 instances, 3,600 warm-up/sample frames, 10 rounds, 600 seconds. Instance matrices and matching property blocks are reused, and instanced draws split at 1,023. Static Combine runs only on the sample's owned root. Camera, render target, geometry, material, combined meshes and scene have one owner and a fixed cleanup budget.

Comparison and scan/sample association use the original current-domain frozen details. Perform them and export before a PlayMode exit that reloads the domain. After reload, MCP retains compact terminal receipts and original report paths; it does not recreate live sample details or resample to satisfy a comparison. Verified report files remain independent evidence for offline analysis.

Built-in and URP use different original shader names. URP configuration comes from an optional assembly constrained to URP 14–17. HDRP/custom SRP retain common facts and explicitly unknown specialized eligibility; no benchmark is provided for them. XR frustum facts remain geometric and do not prove stereo visibility. Public facts and shaders still require the project's supported Unity/pipeline matrix validation; the code does not substitute compilation for image/performance acceptance.

The sample assigns only its own scene/camera an unused scene-culling bit, checks conflicting external camera masks, and changes no user cameras or layers. Other project workloads remain active, so aggregate comparisons are conditional observations, not causal device-performance conclusions.

During an explicitly started sample, an owned temporary `Application.runInBackground` override permits real Player frames without acquiring focus. The original value is retained in its ownership receipt, restored after native scene cleanup under the original cleanup authority/deadline, and read back before cleanup can be verified. ProjectSettings are not saved. Failed/expired restoration remains unverified; the receipt is not automatically replayed. Report-worker observation does not require another Player frame.

Disable, cancellation, mode change, compile/reload and shutdown stop admission and release owned resources within their original eligibility. Flow children clamp their budget to the original action/Case/suite remainder; each technical release checks the original executor's captured Executing/Cleaning resource authorization. Expired or hard-terminated owners retain unverified occupancy rather than dispatching late Stop/Destroy/unload. Reload tombstones retain original targets, resources, capture/output paths and deadlines for diagnosis, never automatic restoration. Closing the window releases its overlay but does not cancel a shared scan or sample.

Narrow fixtures are in `Tests~/UPilot.Tests/Tests/Editor/RenderingDiagnostics`. `rendering-samples.flow.json` exercises the three variants through the real original Flow/Profiler owners, temporarily changes only the in-memory plugin switch, restores it in Finally, and verifies report receipts and scene release. It is separate from ordinary NUnit metadata/pagination/read-only tests.

Original implementation is based on public Unity APIs and the approved behavior contract. No UnityFramework source shader, material, scene, project settings or unknown-license utility was copied.

## Recorded acceptance — 2026-12-02

Canonical project: `Tests~/UPilotTest`, Unity `6000.4.0f1`, URP 17.x, Windows/D3D12. The project manifest declares URP `17.6.0`, while `packages-lock.json` resolves built-in `17.4.0`; the exact live package patch version was not independently verified. The 27 Rendering native cases have cumulative passing evidence in `Logs/UPilot/Reports/Acceptance/Observations/three-plugins-native-full-03.json` through `-06.json`: 21 existing cases, the repaired Variant/nested-prefab case, four background-baseline cases, and the empty-marker-summary refusal case. These are targeted runs across code revisions, not a single 27-case run. Earlier failed observations remain retained.

The final real Flow operation `op-61b666ac-8d22-48e3-8d1d-0f8d6c3e83a2`, suite `fddc5dfb52fc460e88463ad2ec152459`, completed `Succeeded`, cleanup `Verified`, evidence `Verified`, report `Written`. Its observation is `three-plugins-rendering-flow-status-04.json` in that same directory; its original case report is `Logs/UPilot/Flow/Runs/Flow-2026-12-02_16-57-22/report-Rendering baseline_static_instancing original-profiler acceptance.jsonl` (case `14f5d576fd8a4d279ee9979d5a50d082`).

Each workload used 10 instances, two warm-up frames, eight requested sampling frames and one round. The original Profiler recorded seven samples of `Camera.Render` per workload, with native discovery unit `TimeNanoseconds` normalized to `ms`. All three original JSON reports contain matching nonempty summaries and positive averages. The following SHA-256 values were independently read from those local report bytes after completion; they are not remote/download verification.

| Workload | Original sample ID | Original capture ID | Average (ms) | Report SHA-256 |
|---|---|---|---:|---|
| Baseline triangle | `cb73ade8-b3f6-440e-9436-06c18c34be02` | `profiler_20261202_085734_552` | 0.0036817143 | `168ABE8E6366631F89238D48C39609C3F70DB31B59116E900F44534055702C6C` |
| Static quad | `9459a7a6-e0b6-4b7c-8db0-42d8e5980488` | `profiler_20261202_085735_801` | 0.0034418571 | `25A5385CB4F1D4A2288A780A77678B76DF1E32D54E9A5D9BF3F30111D7BCEC49` |
| Instancing triangle | `2dcee641-28c0-4431-8649-a14ba6898b98` | `profiler_20261202_085736_944` | 0.0036314286 | `B25C32038514EFCA294E3CCA65FFFE40139AE84C5BF30A825A55883F575DE689` |

The reports are under `Logs/UPilot/Diagnostics/Profiler/`, respectively `20261202_085734_554_rendering-cb73ade8-b3f6-440e-9436-06c18c34be02-0.json`, `20261202_085735_802_rendering-9459a7a6-e0b6-4b7c-8db0-42d8e5980488-0.json`, and `20261202_085736_945_rendering-2dcee641-28c0-4431-8649-a14ba6898b98-0.json`.

All three resource receipts verified scene absence, `ownedObjectsReleased=true`, `remainingOwnedObjects=0`, and restoration/readback of the original `runInBackground=false`. Baseline-versus-instancing comparison succeeded with no mismatches; static quad was not compared against triangle geometry. Association succeeded for original instancing capture `profiler_20261202_085736_944` and scan `381bfbb0-aacb-48d9-9150-a29854711c2a` / snapshot `e70af50e-6b0a-4a52-a451-31f560d38992`. Finally restored the plugin baseline and EditMode. The independent final capability observation `three-plugins-rendering-final-capabilities-01.json` confirms `enabled=false`, `hasActiveWork=false`, `cleanupPending=false`, and empty owner.

This is mechanism and resource-lifecycle acceptance. The short aggregate measurements do not support a performance ranking, draw-call-count claim, verified native observer overhead, or per-object GPU attribution. Built-in/URP14 image and isolation coverage, broader pipeline/version matrices, and visual shader correctness remain unverified by this run.
