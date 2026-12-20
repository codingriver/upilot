# Memory Explorer

Memory Explorer is a separately compiled optional plugin (`memory-explorer`). It defaults off. Inspect `unity_memory_capabilities` before selecting a format or capture Provider. Registration, compilation, enablement, callability and verified capture are different facts. The plugin window can analyze offline files without starting the MCP Server.

## Use the original task and lease

1. Inspect capabilities and the exact source file or target. New tools use one structured `request` argument; discover its current schema with `unity_tools_find`.
2. Read the current Server lifetime. Submit `unity_memory_start` with a fixed UUID `requestId`, `expectedServerLifecycleId`, explicit `kind` and bounded options. Import never modifies the source. Capture explicitly targets the Editor and never silently switches the Profiler target.
3. Observe the returned original `taskId` with `unity_memory_status`. A lost reply is observed with that same ID; do not repeat native capture. Cancellation acceptance or an expired deadline does not prove the native capture stopped.
4. Keep `snapshotId` and its separately returned `leaseId`. Queries, comparisons and exports require the caller's lease; A/B operations need both original leases. `unity_memory_open` acquires a separate lease for an already loaded snapshot. `unity_memory_close` releases only that lease.
5. `unity_memory_query` and `unity_memory_object` create bounded analysis tasks. Read frozen results with `unity_memory_results`, retaining the returned cursor and original query. The final lease releases the associated hot cache; there are at most two hot snapshot identities, not two clients.

## Interpret evidence

Views cover native/managed objects and types, delegates and targets, static fields, GC handles, heap sections, references, roots, fields and bytes. Compare counts and sizes independently. Addresses identify locations inside one snapshot, not persistent objects across captures. Duplicate strings or byte matches are candidates; they do not establish safe reclaimable memory.

Legacy `.heap` files may contain native sizes already narrowed to Int32 by the old producer. New 64-bit fields cannot restore discarded precision. Negative legacy sizes are invalid/unknown; legitimate negative comparison deltas mean a decrease. Respect provenance and coverage warnings. Unknown references, incomplete crawling and truncated root searches cannot support a definite leak or retained-size claim.

The versioned `.upmem` representation records segment hashes and source information. File-format support comes from the current Provider, not a filename extension. Large inputs remain subject to explicit input/allocation budgets. Do not assume every Unity Memory Profiler package format is supported.

Canonical heap sections use bounded on-demand residency; the detailed legacy GUI explicitly prepares its resident view on a worker and may reject a view exceeding its budget. A successful native capture and successful import/analysis are separate results. Preserve a capture file and its original receipt when later import fails; fix or re-import that file without requesting another capture.

## Resources, reports and Flow

Keep original IDs, fixed deadlines and report hashes. Domain Reload does not replay work; an interrupted native capture with unverified occupancy prevents conflicting recapture. Late file existence alone is not a completion receipt. Report cleanup separately from analysis success.

Reports use the MemoryExplorer root under `Logs/UPilot/Reports`; user source snapshots are never retention targets. Exported artifacts are owned outputs, not proof that their source analysis had full coverage.

For Flow use the compiled `upilot.memory.analyze` Step under its original occurrence. Discover the actual Step schema and validate a complete plan. Do not call Step callbacks directly or wrap an uncertain capture in a new task.
