# Memory Explorer

Memory Explorer is an optional UPilot Editor plugin (`memory-explorer`). Its source
is derived from Peter Schraut's Heap Explorer 4.0.0 under MIT; see
[LICENSE.HeapExplorer.md](LICENSE.HeapExplorer.md) and `source-manifest.json`.
Original icon/font assets were not copied. The editor uses Unity built-in assets.

## Assemblies and entry points

- `Core` contains bounded IO, fixed task budgets, object identities and wire DTOs.
- `Editor` contains snapshot adapters, analysis, leases, queries and the retained
  detailed visualizers. It has no dependency on UPilot Core, Flow or Python.
- `Optional/MemoryExplorer.UPilotIntegration` registers commands and settings.
- `Optional/MemoryExplorer.UnityLegacy` isolates the public experimental Unity
  snapshot-file API. Despite the historical folder name, it compiles in Unity
  2022.3 and Unity 6. No Memory Profiler package is installed implicitly.
- `Optional/MemoryExplorer.Flow` exposes `upilot.memory.analyze`, using the
  accepted Flow callback/owner and releasing its own snapshot lease in cleanup.

`UPILOT_DISABLE_MEMORY_EXPLORER` removes all plugin assemblies. Runtime disabling
requests cancellation, closes owned windows and preserves unverified native
capture occupancy. It does not restart Unity or the UPilot service.

## Formats and evidence

| Format | Reader/writer behavior |
| --- | --- |
| Legacy `.heap` v1/v2 | Strict header/table versions, bounded strings/counts and exact reads. Legacy native sizes remain marked as originally Int32. Compatible export refuses Int64 values which cannot fit the old table. |
| `.upmem` v1 | `UPMEM001` magic, versioned provenance, chunk directory, offsets/lengths, per-chunk SHA256 and final commit marker. Native sizes are Int64; each heap section is a separate chunk. Publication replaces an exclusive temporary file atomically. |
| Unity raw `.snap` | Uses public `UnityEditor.Profiling.Memory.Experimental.PackedMemorySnapshot.Load`, disposed by the same worker that reads it. Actual supported Unity combinations require a successful real capture/import test; file extensions do not establish compatibility. |

Import publishes a canonical artifact alongside the report. Source files are
opened read-only and hashed before/after conversion. Producer metadata is
preserved; missing historical fields remain unknown. Processor provenance is
separate. Derived objects and reference indexes are rebuilt from original tables.

Canonical heap sections retain only directory metadata until requested by a
worker. Cache misses verify the original chunk hash and use a bounded LRU section
cache (at most 128 MiB and at most one third of the accepted allocation budget).
The crawler and MCP byte queries share this reader. Legacy/raw input still has a
conservative conversion peak preflight; after conversion its heap arrays are
released and backed by the actual canonical chunks. Object/type/index metadata
remain resident. The detailed upstream GUI explicitly prepares/pins its heap
data on a worker before opening; its synchronous property visualizers never
initiate disk reads. Full GUI preparation or an individual section exceeding
the accepted memory budget is rejected. These are section-level reads, not
memory mapping or an assertion that every 2 GiB file fits a 512 MiB budget.

All reference results have partial coverage: the legacy crawler omits some
nested value-type references. Root results are a bounded shortest-path subset;
absence of a path is not absence of references. Duplicate strings use decoded
content equality; pure value-layout objects/arrays use SHA256 candidates followed
by complete bounded byte comparison, while reference-containing/unknown layouts
are explicitly excluded. Native duplicate groups use a type/name/size heuristic.
Neither proves reclaimable bytes or a leak. No retained-size/dominator claim is
made. Local resource previews are current-project candidates, not authentication
of a historical object.

## Thread and lifecycle boundaries

Capture dispatch and target selection occur on the Editor thread. Parsing,
hashing, indexing and output IO occur on workers. No Unity object getters are
invoked by byte/field queries. The native capture API is not cancellable: a
cancelled observation revokes publication while `CapturePending` retains the
provider occupancy until the original callback. A reload keeps a SessionState
receipt containing task, path, target/Profiler identity, original budget and
monotonic dispatch timestamp. It never replays capture; absent termination
evidence blocks the next capture in that Editor lifetime.

For the installed Unity 6000.4.0f1, read-only IL inspection of
`UnityEditor.CoreModule.dll` (SHA256
`f5716730864adbfe4e4cc717c3f49e351377421305e80c0aad43055fd5e4c665`)
traced `PackedMemorySnapshot.Load` through `MemorySnapshotFileReader.Open`,
`BuildChapters`, `Chapter` and `Block`: these use `System.IO.FileStream` and
`BinaryReader`, per-instance buffers and memory conversion. `Dispose` closes the
reader. The traced conversion helpers also use `Debug.Assert` and
`UnsafeUtility` memory-copy primitives. There is no live Unity object traversal
in that file-reader path. This inspection is separate from the actual worker
capture/import regression fixture, and is not proof for every future Unity
version.

## Verification entry points

`CodingRiver.UPilot.Tests.MemoryExplorer.MemoryExplorerTests` covers bounded
legacy input, identity collisions, comparison deltas, assembly distinctions,
atomic truncating export, cancellation preservation, byte ranges and canonical
Int64/checksum round trips.

`CodingRiver.UPilot.Tests.MemoryExplorer.MemoryCaptureProviderTests` is an
explicit real-capture acceptance fixture. It dispatches once into its own
temporary directory, observes the original receipt, verifies output, imports on
a worker and publishes a canonical artifact within one fixed deadline. If the
native callback or worker remains unresolved it retains the workspace and
reports cleanup as unverified; it never retries capture. Run it separately from
the pure fixture, using the repository's canonical Unity Runner procedure.

Compilation, pure-format tests and real provider acceptance are separate
evidence. Consult the current test reports before stating a Unity version has
been accepted.

## Recorded native and Flow verification

On 2026-12-02 in the canonical Unity 6000.4.0f1 project, native run
`64b5bd7a-8b1d-4554-9bbe-1f75b7597a9e` passed all **25 Memory tests** selected
in that run: 15 bounded-format/analysis cases and 10 production protocol-envelope
cases. The enclosing selection passed 63 tests and completed cleanup. Evidence
is `Tests~/UPilotTest/Logs/upilot/Reports/Acceptance/Observations/three-plugins-native-full-02.json`.
This selection excludes the separately failed real-capture import below.

The separate offline-import Flow operation
`op-de20aa43-0148-402f-b203-42bdc4d09e28`, suite
`91294c2e14c24dff84a5b15b5b0e46ed`, completed successfully with verified evidence
and cleanup, a written report, no pending worker and no unresolved resources.
The observed status is recorded in `three-plugins-memory-flow-status-02.json`
under the same observations directory. Its actual suite, case and execution
reference byte ranges and `junit.xml` were read back and matched their recorded
SHA256 values. The run directory is
`Tests~/UPilotTest/Logs/UPilot/Flow/Runs/Flow-2026-12-02_16-41-12/`.

- Original import task: `4635636c-ed65-420f-82d0-e038d7665232`.
- Published artifact: `Logs/UPilot/Reports/MemoryExplorer/4635636c-ed65-420f-82d0-e038d7665232/snapshot.upmem`
  relative to the canonical project; **981 bytes**, `UPMEM001` magic, SHA256
  `f44267acf7d7260c64c44f827e432010af6d6ba5003de46cf78f324a8f92b34d`.
  The file hash matches both the committed Flow output and the Memory report.
- Production analyze-step cleanup completed through its owner-bound lease-close
  path. The Flow report marks this cleanup verified; no independent live
  lease-table readback was performed.
- The Finally fixture restore completed. Its execution journal records the
  original runtime enable baseline as `false` at sequence 6 and removes the
  restoration state at sequence 33. The owned temporary fixture directory
  `upilot-memory-flow-765b544c63b8437e8255f689ccc13fc7` was independently confirmed
  absent afterward. This fixture changes runtime state only, not preferences.
- A subsequent official live capabilities observation,
  `three-plugins-memory-final-capabilities-01.json`, confirms `enabled: false`,
  `hasActiveWork: false`, `cleanupPending: false` and an empty `activeTaskId`.
  This independently verifies the visible restored plugin state; capabilities
  do not enumerate individual leases.

This Flow used a small synthetic legacy heap with no object payload. It verifies
the import, canonical publication, output and cleanup integration, not raw Unity
snapshot decoding or realistic heap/reference coverage. Its task explicitly
reports `coverage: partial` and `captureStatus: notRequested`. The operation's
`executionTermination` is `Unknown` and its separate `editorVerification` is
`not_requested`; neither is promoted to a verified result.

## Observed capture capacity boundary

On 2026-12-02, the Unity 6000.4.0f1 acceptance run
`cc0adcb5-a73b-4617-90ce-11cee3d792ef` dispatched one real Editor capture. Its
matching callback completed and the retained `capture.snap` was nonempty:

- Length: **4,337,193,223 bytes** (approximately 4.039 GiB).
- SHA256: `46572f5eb9436f6bc88b09a3c7e82f4e3f98bbcc55843f84560f406df06eb22b`.
- Retained directory: `%TEMP%/upilot-memory-acceptance-c37d8c18d26544e0b6a7a7bc8456e416/`.
- Overall test: **failed at the raw-import capacity preflight**. Runner cleanup
  completed with released resources and an empty unresolved-resource list.

The 512 MiB resident allowance reserves 32 MiB of overhead and admits this
full-table legacy/raw conversion path only when
`sourceLength <= (512 MiB - 32 MiB) / 4`, namely **125,829,120 bytes (120 MiB)**.
This is a conservative guard, not a measured peak-memory assertion. The observed
file also exceeds the production service's independent **2 GiB input ceiling**;
the fixture reported the resident-preflight rejection, while a normal service
import would reject the input ceiling first. Canonical section caching cannot
make this initial raw conversion bypass either boundary.

Thus this run establishes a successful capture receipt and retained file, **not
a successful raw import, managed-object decode, reference graph or end-to-end
capture-and-analyze acceptance**. No raw parser/graph acceptance is inferred from
the file hash. The original source is retained for read-only diagnosis; limits
were not enlarged, the failed test was not reclassified, and capture was not
repeated. Small legacy/canonical fixture tests and the separate Flow-import run
exercise independent parts of the pipeline and do not supersede this result.
