# Project and asset analysis

Use this reference for project stack discovery, script dependencies and structural
asset/prefab audits. Apply the [common contract](common.md) first. These inspection
workflows do not authorize asset edits, deletes, reimports or runtime simulation.

## Choose the evidence source

| Question | Tool | Main limitation |
|---|---|---|
| Unity version, declared packages and assembly layout | `unity_project_stack_detect` | File inventory, not full installed/runtime capability proof |
| One script's members and possible usages | `unity_script_analyze` | Source regex and token matches, not semantic symbol resolution |
| Dependencies around selected scripts/types | `unity_script_dependency_graph` | Heuristic source edges, not a compiler or call graph |
| Asset file or serialized-object references | `unity_asset_dependencies` | Coverage and evidence mode determine what an edge proves |
| Components and selected serialized fields in a prefab | `unity_prefab_query_components` | Bounded structural inspection |
| Collider/Rigidbody configuration across known prefabs | `unity_prefab_physics_audit` | Asset structure, not runtime physics behavior |

Use exact asset/script paths when known. Start from the requested module or asset set
and return the findings needed for the decision, rather than dumping the entire
project. Discover the current tool schema before using optional fields; the tools
do not share one generic scope or pagination model.

## Project stack and C# dependencies

`unity_project_stack_detect` reads project version, package declarations and assembly
definition files. Its `testAssemblies` is a name/reference-based hint; use
`unity_test_list` for authoritative native test discovery. An empty package result
does not by itself prove there are no packages, and `hasEditorCode` is not an
exhaustive determination of assembly Editor/platform restrictions.

For one script, prefer `unity_script_analyze(pathOrType="Assets/.../Example.cs", ...)`.
Type-name lookup matches a candidate file stem and can be ambiguous. Set
`includeUsages=false` for member-only inspection, or `includeMembers=false` when
members are irrelevant. Honor `resolution="source-regex"` and
`confidence="heuristic"`; token matches are leads to inspect, not proof of a call.

Use `unity_script_dependency_graph(roots=[...], direction="outgoing", maxDepth=...,
includeEditor=...)` for selected roots. `direction` can be `outgoing`, `incoming` or
`both`. Inspect `resolvedRoots`, `rootMappings` and `missingRoots` before interpreting
edges. A small `maxDepth` bounds traversal depth, not the initial source indexing cost.

The current source inventory walks C# files physically under the project's `Assets`
and `Packages` directories, excluding `Library`. External local package roots and
package-cache code may therefore be absent. Simple type-name indexing can conflate
names across namespaces, and `includeEditor=false` filters `Editor` path segments
rather than evaluating all asmdef/platform constraints. Verify important conclusions
against the actual source/asmdef and installed package paths. These tools have no
general `maxResults` or `timeBudgetMs` parameter; do not invent one or imply that a
small result request guarantees a small scan.

## Asset references

Start with `unity_asset_get_info` for identity/type details, or
`unity_asset_subresources_list` when the question concerns sub-assets. Leave
`includePreview=false` unless preview AnimationClip sub-assets are relevant.

For ordinary forward file references, use
`unity_asset_dependencies(assetPath=..., evidenceMode="file", direction="forward")`.
Choose `recursive` deliberately. File dependencies do not identify the specific
serialized field or prove that runtime execution reaches that dependency.

Use `evidenceMode="object"` only when serialized-object evidence is needed. Reverse
queries require an empty `assetPath`, a `referenceQuery` and explicit `scope` folders
under `Assets/`; inspect the current schema for their nested fields. Forward queries
do not accept `referenceQuery`, `scope` or `continuationToken`.

Keep `maxNodes` and `timeBudgetMs` bounded and inspect reported coverage, truncation,
errors and continuation information. Reverse queries support `continuationToken`;
resume with the same semantic query. A partial result with no references is not proof
that an asset is unused or safe to delete. `runtimeBoundary="ExcludeAssetsEditor"`
is an object-mode path boundary, not a guarantee of runtime reachability.

Respect the returned `readOnly` and `changedEditorState` evidence. Missing fields mean
the state-change evidence is unknown, not that no state changed. Structural reads
are not permission to save, unload, repair or remove assets found during inspection.

## Prefab components and physics

Use `unity_prefab_query_components(prefabPath=..., componentType=...)` for a specific
component question. Keep `maxDepth` and `maxResults` proportional to the task. Disable
`includeSerializedFields` when names/counts suffice; enable `followObjectReferences`
or `includeNestedPrefabContents` only when the question requires them, with a bounded
`referenceDepth`. Distinguish nested contents and followed references from components
physically belonging to the requested prefab.

Use `unity_prefab_physics_audit(prefabPaths=[...], maxResultsPerPrefab=...)` for an
explicit prefab set. It inspects 2D/3D colliders, triggers, rigidbodies, layers,
active/enabled state and collider-to-rigidbody relationships without entering Prefab
editing mode. Review per-prefab errors and result limits before comparing counts.
High counts or a missing relationship are findings to evaluate in context, not
automatic defects. The audit does not simulate contacts or validate gameplay physics.

Report paths, relevant evidence, scan limits and the smallest actionable findings.
If a fix is requested, follow the separate preview/apply workflow in
[Editor operations](editor-operations.md); an analysis result alone is not a patch
approval. Use `upilot-flow` when behavioral verification requires an actual scenario.
