# Repository Agent and Skill maintenance

Resolve `<UPILOT_SOURCE>` to the confirmed repository root. Apply the standing
[template ownership rules](../../../../AGENTS.md#template-first-maintenance).
This reference supplies repository authoring and validation steps. Generic project
synchronization, evidence baselines, hash interpretation and offline fallback are
maintained once in [upilot-setup installation](../../../../skills/upilot-setup/references/installation.md#complete-integration-synchronization).
Read that procedure before synchronizing.

## Select the authoritative source

| Content | Authoritative source, relative to the repository |
| --- | --- |
| Repository development constraints | `AGENTS.md` |
| Repository development and acceptance procedures | [Contract index](contract-index.md) and [upilot-acceptance](../../upilot-acceptance/SKILL.md) |
| Python Server implementation, logging and state storage | [upilot-server-development](../../upilot-server-development/SKILL.md) |
| Rules for projects using UPilot | `skills/upilot-mcp/AGENTS.md.template` |
| Distributed Skill entrypoints and metadata | Manifest-declared `skills/<name>/SKILL.md.template` and `agents/openai.yaml.template` |
| Distributed references, scripts and other resources | Their package-source files, without extra templates |
| Shared reference | Manifest `sharedFiles.source`; destination copies are generated |
| Retired historical documentation and evidence | `Documentation~/`; it is not an Agent procedure source |

The manifest is `skills/upilot-mcp/template-manifest.json`. Repository discovery
pointers under `.agents/skills/<declared-name>/SKILL.md`, generated package files,
installed Skills and project managed blocks are outputs.

Edit the six repository-only Skills in their own directories under `.agents/skills/`.
Use the [contract index](contract-index.md) to choose the owner. Run the active Skill Creator's
`scripts/quick_validate.py <skill-directory>` on each edited Skill. Check changed
links, named code paths and test selectors against the checkout. Generation,
manifest versioning and project synchronization below apply to distributed content.

## Built-in Steps and their guides

Use the canonical project's `unity_automation_tests_catalog` result (not `unity_tools_find`) for the two
compiled inventories. Check the [cross-version procedure](../../upilot-flow-development/references/catalog-maintenance.md)
before touching published tables. When the canonical receipt covers every production
declaration, run these commands from `skills/upilot-flow`:

```text
python scripts/export_focus_matrix.py --catalog <receipt> --kind index --output references/builtin-step-index.md
python scripts/export_focus_matrix.py --catalog <receipt> --kind focus --output references/flow-focus-matrix.md
```

Run each with `--check` against the same receipt. Source validation compares
both ID sets with production declarations; this detects drift without assuming every Editor can use every Step.
For changed examples run `unity_flow_validate` on the package source (no Start) and inspect inner `ok`,
`started`, diagnostics and deferred output bindings. Test a wrong output path as a negative control.
For the shipped tracing lesson the repeatable read-only regression is
`python upilotserver~/scripts/check_flow_skill_examples.py --port <verified-port>` from the repo root.
Only actual execution establishes hits, timings, or physical release. Never regenerate from historical documents.

## Complete a distributed editing batch

1. Edit the authoritative source. Increment `agentRulesVersion` for distributed
   Agent behavior changes and `skillPackVersion` for every distributed file or
   template change, including the Agent template. Leave the UPM package
   version to the release workflow. Give new distributed files/directories their
   Unity `.meta` files.
2. From `<UPILOT_SOURCE>/skills/upilot-mcp`, run:

   ```text
   python scripts/render_skill_pack.py --write
   python scripts/render_skill_pack.py --check
   python scripts/check_skill_pack.py --mode source
   ```

   Generation also refreshes thin repository discovery pointers for all
   declared Skills. Source profiles use the manifest defaults. Stop before project
   synchronization if generation or validation fails.
3. For repository maintenance, select `<UPILOT_SOURCE>/Tests~/UPilotTest`.
   Read its local rules and confirm its absolute identity with `unity_mcp_status`
   (`connected=true`, `serverReady=true`). The acceptance project's UPilot package
   must resolve to the source just edited. Do not automatically synchronize another
   test project or an external client project. If its native tools are unavailable,
   use the existing exact-project client described in [acceptance](../../upilot-acceptance/references/acceptance.md).
4. Follow the setup reference's complete sequence: check all targets and source
   context, collect the pre-apply rule-byte baseline, apply synchronization, then
   inspect every target and migration result. Validate all installed Skills
   with `check_skill_pack.py --mode installed --root <SKILL_DIRECTORY>`.
5. After successful installed validation, record the repeat-sync baseline, perform
   one actual repeat synchronization, compare the complete file set, hashes,
   full-precision timestamps and backup inventory, then perform the full check
   again. Require all declared targets to be `current`: three rule files and all declared
   Skills in each of `.agents/skills` and `.claude/skills`.

Before any legacy `upilot-unity-mcp` migration, also retain its complete file
inventory and exact hashes, including customized files, metadata and Unity `.meta`
files. After the synchronizer verifies replacements and retires the legacy tree,
compare its retained backup to that inventory. Report an incomplete migration
with its recovery material; do not retire the old directory by hand.

For template/Markdown/checker changes, use source, link, generation and installation
checks. They do not require an unchanged Unity compile or test run. C#/assembly
changes separately use correlated compilation and narrow tests. Report the
actual completed layers and any incomplete targets. A manual save does not schedule
background generation or synchronization.
