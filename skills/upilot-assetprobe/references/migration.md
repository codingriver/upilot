# Migrate an existing standalone AssetProbe installation

The built-in copy retains the `Codingriver.AssetProbe.Editor` assembly/namespace,
source `.meta` identities, visible **资产审计中心** name and existing preference keys.
It is a module within the UPilot UPM package, not a second nested UPM package.

Before changing an actual project, inspect its resolved UPM dependency and existing
AssetProbe source modifications. Preserve a verified copy of customized source and
configuration. Remove the old `io.github.codingriver.assetprobe` project dependency
when adopting the built-in copy; do not leave two copies of the same assembly or
asset GUIDs in the project. Do not delete the standalone source repository or user
preference data. Package removal and source deletion are different actions.

Use `upilot-setup` for the requested package/project integration change. After the
package resolves, verify the intended Unity project, compilation and the module's
catalog. Enable AssetProbe manually in **UPilot → 高级设置 → 插件**, then open
**资产审计中心**. The switch defaults to off and remains independent of whether
the MCP Server is running.

Check one bounded read-only audit in the original scope and compare findings,
coverage, filtering, Prefab summaries and exports. Existing saved GUI defaults must
remain intact. The MCP API uses explicit parameters and does not inherit GUI drafts.
Do not silently replace the old project manifest, change unrelated packages, clear
preferences, run Collider edits or launch a complete regression suite merely to
finish migration.
