# Tool Boundaries

- Server registration, client injection, and successful invocation are separate capability states.
- Query capabilities before declaring a missing client-side tool unavailable.
- For Flow business tests, load `upilot-flow` and its `references/automation-steps.md` before authoring or execution. The official executor owns the complete plan lifecycle; a Skill composes and calls it. A denied Flow run cannot be replaced by individual Step callbacks, a Task wrapper or another executor. Preserve an established genuine non-Step approach; default unspecified business tests to Flow. Native tests and standalone builds use [native-tests-builds.md](native-tests-builds.md).
- Read/list/find/get before destructive or persistent operations.
- Do not place destructive calls inside automatic retries.
- `unity_upilot_update` is an explicit coordinated official HTTPS Git stable-tag and Python Server upgrade (update protocol v2), requires effective project write access and exact service identity, and rejects active work. Keep its fixed update ID through Server replacement and Domain Reload; `unity_upilot_update_status` only reads the original record and cannot resume, retry or renew it. A generic `unity_package_add` is not a substitute for this self-update contract.
- `unity_task_execute` retries only idempotent, non-destructive operations.
- For reflection, the bounded C# subset, temporary CLR types or cross-call handles, read [execution-tools.md](execution-tools.md). These are distinct public tools with explicit schemas, not fallback engines to retry after effects. A closed session is terminal; closing it does not reclaim generated CLR types.
- Mouse, keyboard, and drag tools affect the real focused UI and are layout-sensitive.
- `unity_snapshot_capture` generates project-relative artifacts and is non-idempotent. `unity_snapshot_baseline_compare` is observational but writes non-evidence diff/heatmap diagnostics.
- `unity_snapshot_baseline_update` is the only managed-baseline write path and always requires dry-run inspection plus the matching current-state confirm token. Use standing authorization for needed updates without another human approval; never automatically retry an uncertain write or replace a baseline merely to hide a failing comparison.
- Manual Unity YAML editing is a last resort and must preserve GUID/fileID integrity.
- Follow [editor-operations.md](editor-operations.md) after C# or assembly writes. External compilers and shell Unity batchmode cannot replace the correlated Unity compile/test workflow.
- Persistent jobs initially cover only tests and package acceptance. They store identities, deadlines and report references in the existing project SQLite database; uncertain starts are never replayed.
- `RecoveryRequired` and `cancel_requested` are non-terminal. A stopped Python observer does not prove the Unity business operation stopped.
- Prefab patch v1 is a guarded single-file commit with backup and conditional restoration, not a global transaction. External changes prevent automatic restoration. Enum names only; arrays may only retain their structure.
- Scene-summary traversal is bounded. Root enumeration and individual native calls cannot be preempted; reported elapsed time and partial coverage are authoritative for the work actually observed.
