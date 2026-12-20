# AssetProbe read-only audits

Start with `unity_assetprobe_status()` for the installed module's catalog and enabled
state. The static MCP tool list is not proof that the module is enabled or that the
current Editor permits a new scan. Disabled, missing, incompatible and unknown are
different outcomes. Keep the plugin disabled unless the user manually enables it.

## Select one audit and its real source scope

`auditType` uses existing case-sensitive AuditMode names:

| Modes | `scope.kind` |
| --- | --- |
| `DirectDependency`, `RecursiveDependency`, `DependencyHierarchy` | `Asset` |
| `DirectReverseDependency`, `RecursiveReverseDependency`, `ReverseDependencyHierarchy`, `SpriteExactReference` | `AssetSearch` |
| `PrefabNested`, `PrefabVariant`, `PrefabOverride`, `PrefabReference` | `PrefabFolder`, `SelectedPrefab` |
| `PrefabDependencyHealth` | `PrefabFolder` |
| `SceneObjectReference`, `SceneObjectStatistics` | `CurrentScene`, `LoadedScenes`, `SelectedRoot` |
| `ComponentUsage`, `MissingScript`, `MissingSprite`, `MissingReference`, `HierarchyConvention`, `UITextLocalization` | All five object scopes |
| `PrefabColliderStatistics` | `PrefabFolder`, `SelectedPrefab`, `CurrentScene`, `SelectedRoot` |

The five object scopes are `PrefabFolder`, `SelectedPrefab`, `CurrentScene`,
`LoadedScenes`, `SelectedRoot`. A directory scope requires `folder`; an asset scope
requires `targetAssetPath` or `targetGuid`; `AssetSearch` requires both target and
folder. Use normalized project paths (`Assets/...` or `Packages/...`), not OS paths.
`SelectedRoot` requires an explicit `rootGlobalObjectId`, not current Selection.
`SceneObjectReference` additionally requires `targetGlobalObjectId`.
`SpriteExactReference` additionally requires `targetLocalFileId` as a decimal string;
GUID without local file ID cannot identify one Sprite subasset.

`CurrentResultStatistics`, `SessionStatistics` and `AuditConfiguration` remain GUI
display/configuration capabilities. They are not three additional source scans.
These audit endpoints never edit configuration templates or project assets. Resource
editing and execution use the separate workflow in [asset-operations.md](asset-operations.md).

Use catalog/schema options for the selected mode. Examples include `strategy`
(`GuidIndex`, `Hybrid`, `UnityAssetDatabase`), `maxDepth`, `includeLoadedScenes`,
`componentType`, convention filters and text/localization checks. Unknown options,
irrelevant mode options and unsupported scope combinations are rejected. Defaults
are explicit API defaults, not the last GUI values. `ComponentUsage` requires a
component type. `rules={"source":"none"}` bypasses local template selection;
`rules={"source":"inline","template":{...}}` freezes supplied ignore/whitelist
rules. No template name lookup or implicit active-template read occurs.

## Start and observe one original scan

After verifying the project, take `bootstrapReceipt.serverLifecycleId` from
`unity_mcp_status`. Generate a fresh UUID and use it as `scanId`:

```json
{
  "scanId": "8d1b19d5-df34-4597-9ee5-28e48f4d2138",
  "expectedServerLifecycleId": "<current Server lifecycle ID>",
  "auditType": "PrefabColliderStatistics",
  "scope": {"kind": "PrefabFolder", "folder": "Assets/Prefabs"},
  "options": {"includeInactive": true},
  "rules": {"source": "none"},
  "timeoutSec": 600
}
```

Replace the example UUID for a new scan; never reuse an example identity. The fixed
budget is 60–7200 seconds (default 600). An identical repeated start observes its
original acceptance; a conflicting payload with that scanId is rejected. A lost
reply does not prove that no scan started. Query `unity_assetprobe_status(scanId)`.
Do not substitute `unity_task_start`, `unity_operation_start`, callbacks, or an
automatic restart. Busy rejects a new scan rather than enqueueing hidden work.

Only one AssetProbe scan owns the plugin's resources at a time, including GUI scans.
Flow occupancy blocks a competing scan and vice versa. Compilation interrupts the
scan instead of deferring compilation or replaying the scan after reload. Local GUI
audits can run with the Server stopped. Ordinary reconnect does not renew deadlines;
new Server processes do not reconstruct scan queues from reports.

`unity_assetprobe_cancel(scanId)` requests cancellation. Continue observing the same
scan until its terminal and cleanup facts are known. Failure to obtain evidence stays
unknown/unverified; it is not success and does not authorize replay.

## Read a fixed result snapshot

Call `unity_assetprobe_results` only after the run reaches a terminal snapshot.
The default page size is 200 and the maximum is 1000. Query parameters are explicit:
`view` (`detail` or supported `prefabSummary`), `filters`, `search`, `sortBy`
(`Default`, `Name`, `Type`, `Path`, `Depth`, `Status`) and `descending`.
Supported filters include status, result/component type, isTrigger, enabled, active
and Rigidbody presence. A Prefab summary groups the currently matching details,
not all unfiltered rows or all loaded source Prefabs.

Keep the same scan/snapshot identity and query while passing `nextContinuationToken`
back as `continuationToken`. Page reads do not rescan assets or extend the original
execution deadline. Missing/expired results and mismatched tokens must remain errors.

Report these separately:

- **Execution:** succeeded, cancelled, interrupted, timed out or failed.
- **Findings:** counts and severity of actual asset issues.
- **Coverage:** scanned/failed/skipped/incomplete candidates; strategy and fallback evidence.
- **Cleanup:** release verified, pending or unverified.
- **Report:** persisted path, byte count, SHA256 and explicit verification.

Prefab load/release failures and Missing Nested Prefab coverage gaps are scan
failures, not extra successful business findings. Partial results cannot certify the
unread portion. Reports live under `Logs/UPilot/Reports/AssetProbe`; only registered,
verified completed outputs participate in normal retention. Paths and historical
reports do not recreate active work. `Is Trigger=false` does not mean a runtime
collision was observed; this audit does not analyze physics callbacks or runtime cost.
