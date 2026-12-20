# Scoped C# test fixtures

Use the public `CodingRiver.UPilot.Flow` API in `Editor/Flow/Helper/Fixtures/` (assembly `UPilot.Flow.Editor`, via the nested `.asmref`). It is editor-only. Reference `UPilot.Flow.Contracts` as well when using phases or immutable JSON. Do not reference the large `UPilot.Editor` assembly just for fixtures, copy helpers into the project, or call Step callbacks yourself. The pre-existing parent Helper folder has a different assembly binding.

## Select a lifetime

- **One synchronous method:** `FlowFixtureScope.UseLocal<T>(Func<FlowFixtureScope, T>)` returns the callback's value after cleanup and preserves both business and cleanup exceptions if both fail. Return a plain value from the callback, not the owned Unity object; for a void operation, end the callback with `return 0;` (a placeholder, not a passing assertion). `OpenLocal()`/`Dispose()` is available when the caller manages both outcomes. A local scope cannot interrupt blocking synchronous code.
- **One Step occurrence:** set `OwnsTransientResource => true`, open `FlowFixtureScope.ForStep(phase)` in committed `Begin` and retain it on that Step. In the existing `Release(phase)`, call `scope?.ReleaseAndVerify(phase)`. Do not dispose a Step scope lexically, register from Poll, or use a different occurrence. A received exception is a real cleanup failure, not a reason to try again.
- **Across Steps in one Case:** retain a `FlowStateOverride.Record` in `context.Case.State`, **not** a scope, delegate or Unity reference. Commit the prepared record before applying the effect (another committed phase/Step). Use explicit business Finally for restoration. A callback draft is not a durable receipt until accepted.
- **Across test items:** `fixtureGroups` is a separate Suite-owned UI Host/session contract; a local fixture does not opt into it. Never share a cold-start business environment merely to shorten a test.

```csharp
// In a FlowObjectStepBase with OwnsTransientResource => true:
protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
{
    fixture = FlowFixtureScope.ForStep(phase);
    var scene = FlowPreviewScene.Open(fixture);
    var root = scene.CreateRoot("Subject", active: false);
    scene.CreateChild(root, "Anchor");
    // Populate the owned hierarchy, perform business checks, then Succeed().
    Succeed();
}
protected override void Release(FlowCommittedPhase phase) => fixture?.ReleaseAndVerify(phase);
```

`Defer(label, release, isReleased)` and `TrackDisposable(label, owned, isReleased)` register bounded synchronous work and a meaningful readback. Register in acquisition/dependency order: cleanup runs in reverse. A failed item does not hide the business error or stop independent cleanup while time remains. The original cleanup deadline is checked between operations; it cannot preempt an already-running callback. `Unresolved` and the aggregate exception retain failed/skipped labels; repeat cleanup rethrows the retained failure without repeating effects. Do not use `() => true` to claim unobservable release. Console Capture, Snapshot, Gizmos, durable artifacts and workspaces retain their existing resource protocol and ownership.

## Unity objects, prefab contents and editor state

- `FlowPreviewScene.Open(scope)` creates its own preview scene, not an active/replacement scene. Use `CreateRoot` / `CreateChild`; only attach objects the fixture owns to those hierarchies. A foreign root or lost scene identity prevents closing it. `CreateTransientAsset<T>` and `CreateMaterial` own freshly created objects, not the supplied shader or an imported asset. Never move borrowed objects into an owned hierarchy.
- `FlowPrefabContents.Load(scope, assetPath)` owns only the isolated loaded contents of that project prefab. Unload is verified; it never implicitly saves, destroys the asset, or deletes a disk copy. For an ordinary temporary disk asset prefer the existing `upilot.workspace_create/release` and asset/prefab Steps.
- `FlowEditorState.SetSelection`, `SetTool` and `SetPreference` use guarded overrides for the whole selected set plus active object, the current tool, and individual explicitly typed string/int/float/bool EditorPrefs keys. Use the actual key's type. Absence is not an empty or default value. Do not restore the whole Editor, take focus, or clear global Undo.

### Prefab scans and temporary disk assets

For a read-only scan, give each path its own scope. Only the observed value leaves
the callback; one prefab unloads before the next is opened:

```csharp
int CountChildren(string path) => FlowFixtureScope.UseLocal(scope =>
    FlowPrefabContents.Load(scope, path).transform.childCount);
```

A test-created **disk prefab** needs a separate owner. Record its unique path and
original asset identity (e.g. GUID and original asset reference) when creating it.
Release only instances for which the test holds an acquisition receipt. Before
deleting the asset, recheck the path and original identity, then inspect loaded
scenes for connected instances, including inactive ones. A remaining instance,
a replaced asset or an inconclusive lookup means **leave the asset intact and
report why**. Never adopt or destroy a same-named scene root to make the check
pass. After an authorized deletion, verify the asset is absent. `FlowPrefabContents.Load` performs neither the guard nor the deletion.

### Interactions with the real Editor

If the action under test clears Selection, verify that expected transition as part
of the action. Do not treat any empty selection as permission to restore a previous
one. A guarded restore accepts the original value or the known applied value, not
a third party's selection. Undo groups, user windows, production pools and fault
injection remain the responsibility of their actual owners, not the fixture scope.

For actions that touch real windows or scenes, record the relevant loaded/active
scenes, root identities and dirty flags **before** the action, then compare them
after cleanup (and compare affected window/selection identities where relevant).
Report any unexplained difference or missing baseline; do not save, discard or
close a user's scene to make it match. A verified fixture release covers the
resources it tracked, not restoration of the whole Editor.

## Compare, write and read back

For a same-domain typed value, use `FlowStateOverride<T>.Set(scope, label, identify, read, write, applied, snapshot, same)`. Supply a stable target identity and a **detaching** snapshot for mutable values (for an array, clone it and compare its contents). The helper registers cleanup before attempting the write.

For a cross-Step value, use `FlowStateOverride.Prepare(ownerId, targetId, before, applied)`; it performs no write. Use `FlowFixtureIdentity.ForCase(context.Case)` and either a genuinely stable target key, or `FlowFixtureIdentity.Of(originalReference)` to deliberately invalidate a live target on replacement/Domain Reload. Persist `Record`, then reconstruct with `FromRecord(acceptedRecord)` and call `Apply`/`Restore` with the **observed current identity** and explicit read/write functions. Do not pass a saved target ID as proof that the current object is the same. `FlowJsonValue.Null` is present null; a missing CLR `FlowJsonValue` is absent. Restore is a no-op if already at the original value; only the expected applied value may be reverted. A third value, missing ownership, missing original identity or failed readback is unverified. No lookup by name, reacquisition, replay or automatic reload recovery.

Package Flow acceptance source: `Tests~/UPilot.Tests/Tests/Flow/Cases/Core/fixture-helpers.flow.json`.
