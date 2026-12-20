# Temporary UI property diagnostics

Read the common and MonoHook tracing contracts first. Inspect
`unity_monohook_tracing_status`: `uiPropertyCatalog` describes actual managed-call
and sampled-delta support, `uiDiagnostics` describes current-domain sessions, and
`serviceLifetime` is the Unity controller's service lifetime. It is distinct from
the Python Server lifecycle ID used by AssetProbe write tools.

Use `unity_monohook_tracing_ui_start` with a new request ID, that
`expectedServiceLifetime`, explicit target IDs, object/subtree scope, selected
property names and a finite duration. Read the registered schema for current bounds.
Targets/subtree membership and effective budgets freeze at acceptance; new children
are not silently added. Global saved point settings are not rewritten by this view.
`sampleDeltas` defaults to false and must be explicitly enabled for this session.
The current Editor domain retains at most 2,048 accepted diagnostic requests. At
capacity, a new request fails before installing Hooks; existing IDs remain readable
and stoppable. No automatic Reload or request replay occurs. Property-group,
Scene/Prefab Stage and path display filters do not expand the frozen target set.

- `managed_call` means an actual supported managed entry was observed through
  MonoHook. The original arguments, return, exception and call count remain unchanged.
  No target-source edit is needed for a supported entry. Same-value calls are still
  calls; native/internal/extern paths may have no installable managed entry.
- `sampled_delta` means two sampled values differ. It has no caller stack and does
  not establish which setter, animation, layout, Inspector or native path caused it.
  Missing observations or a sample slice overrun are coverage limitations, not proof
  that no write occurred. Do not turn a sampled delta into a managed call claim.

Read events through `unity_monohook_tracing_events`, filtering by
`diagnosticSessionId`, evidence kind and/or property as needed. Use `consume=false`
for ordinary inspection. Shared-buffer consumption, clears, rate limits and drops
can remove records; export contains retained events and reports retention completeness
as unknown rather than claiming a complete history.

Stop the original `diagnosticSessionId` through `unity_monohook_tracing_ui_stop`.
Observe status until its owned hooks are actually released. An uninstall failure
keeps the resource occupied and reports a visible error. Domain Reload, disablement
or a changed service lifetime terminates the current session; no old session restarts.
Normal Hook instruction restoration is technical cleanup, unrelated to asset-write
failure recovery. Opening UGUILayout's tracing navigation only prefills this page.

## Correlating an asset change

Freeze the observed objects and properties before starting the intended action.
Keep the AssetProbe operation and diagnostic session IDs separately. Correlate by
target and time, then check the saved asset through the operation's own readback.
Report dropped events, sampling overruns and missing stacks. Verify retained handles
after stopping and check any temporary fixture or setting restoration separately.
