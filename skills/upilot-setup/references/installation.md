# Installation

1. Verify the Unity project root contains `Packages/manifest.json`.
2. Add `io.github.codingriver.upilot` using an explicit stable release tag. For automated installation, pass the intended tag with `--upm-ref`, or use `--use-local-upm` when validating a local checkout.
3. In the Editor setup page, choose automatic or manual ports and Python independently.
   Verify a compatible Python and the package's locked dependencies. Select an existing
   validated environment or prepare one through setup. The user default can be shared.
   The active binding is local to this project on this machine. A different lock needs a
   matching environment. Keep project endpoints and service identity separate.
4. Editor setup configures Codex, Cursor, OpenCode and Claude Code. Check each result
   independently. The manifest declares `upilot-mcp`, `upilot-flow`, `upilot-diagnostics`,
   `upilot-tracer`, `upilot-assetprobe` and `upilot-setup`.
5. Connect clients to the configured HTTP endpoint, for example `http://127.0.0.1:8011/mcp`.
   Confirm the absolute project path, connection and Server readiness with `unity_mcp_status`.
6. For an old EXE installation, back up the configuration and migrate once through UPM.
   Coordinated v2 upgrades require an eligible official stable tag. Check the installed
   version's capabilities before following [the update procedure](workflows.md).

Automated install:

```bash
python skills/upilot-mcp/scripts/install_upilot.py \
  --unity-project <UNITY_PROJECT_ROOT> \
  --upm-ref <STABLE_RELEASE_TAG>
```

The installer always synchronizes all four supported Agents. Codex, Cursor, and OpenCode deliberately share the `.agents/skills` copy instead of creating separate managed copies under `.cursor/skills` or `.opencode/skills`; Claude uses the independent `.claude/skills` copy.

For a local repository checkout, replace `--upm-ref` with `--use-local-upm`. The installer deliberately has no default UPM version and does not infer one from `package.json`: a remote install must name its tag, branch, or commit explicitly. Use the matching package Server and dependency lock.

To write a Codex project registration, add `--write-codex-mcp project`. It writes only an HTTP URL. Use `--http-port` and `--mcp-name` when allocating a distinct endpoint for another Unity project. Never pass the Unity Bridge WebSocket port to a third-party AI client.

The core install keeps optional providers disabled unless configured. Unified Flow Core, YAML and ordinary typed UI Steps are built in; individual optional Providers retain their capability checks. Load `upilot-flow` and read its `references/flow.md` before choosing provider capabilities or changing optional packages/scripting defines; using the ordinary Flow entry alone does not authorize those changes.

Do not overwrite a non-UPilot MCP registration. UPilot only changes its own named registration and managed integration targets.

## Git ignore rules

Ignore all entries under the project's `.upilot/` directory by default. The
installer and runtime use it for local state, including integration records,
locks, caches, backups, staging files and other runtime outputs.

```gitignore
/.upilot/*
# Uncomment to track a reviewed project configuration:
# !/.upilot/config.json
```

Enable the exception only for a configuration that contains shared project
settings. Review machine-specific paths, saved authorizations and credentials
before tracking the file. Teams can keep a shared configuration example outside
`.upilot/` and use it to initialize local copies.

Unity Editor Agent Setup writes `.upilot-install.json` into every Skill directory that it manages. First install, repeated install, package upgrade, and automatic refresh authoritatively synchronize every declared Skill directory from the current templates, even when a legacy, unmanaged, or locally customized copy is present. Before replacing an unverifiable or locally changed target, UPilot copies it to `<ProjectRoot>/.upilot/backups/agent-integrations/<timestamp>-<id>/` and verifies the backup hash. Clean older managed copies are replaced without a redundant backup. A backup failure blocks that target and leaves it unchanged while other independent targets continue.

Agent rules use the same policy only inside `<!-- upilot:start -->` and `<!-- upilot:end -->`. Project business rules outside that block are preserved. Locally changed or unverifiable managed blocks are backed up before repair. Automatic and ordinary manual synchronization do not prompt for a second customization decision.

Skill validation is read-only. From the selected package's core
`skills/upilot-mcp` directory, run
`python scripts/check_skill_pack.py --mode installed --root <SKILL_DIRECTORY>`
for each installed Skill. Installed mode checks required files, references and
the current schema 2 metadata, template/context and recorded content hash without requiring Unity metadata or repository access.
Unmanaged or changed installations are reported as unverified/failed; the checker
never repairs files, changes endpoints or rewrites the installation marker.

## Complete Integration Synchronization

Project managed blocks, installed Skill files and installed templates are outputs.
Use the official synchronization route rather than editing them or adding package-wide
UPilot instructions to unmanaged project/parent rules. Preserve genuine business
rules/Skills and parent inheritance. If the package template source is unavailable,
report it and leave outputs untouched rather than treating an installed copy as the source.

### Synchronization and verification

1. Confirm the authorized target project's absolute path. Call `unity_mcp_status`, require
   `connected=true/serverReady=true`, and match `paths.unityProjectAbsolute` to that path.
2. Call `unity_agent_integrations_check()` and inspect the template source, versions,
   context, and all manifest-declared targets. Confirm the source belongs to the selected project's
   intended installed UPM package; do not apply another project's templates. Preview
   is also available through `unity_agent_integrations_sync(apply=false)`.
   Before the first apply, collect the rule-preservation baseline described below.
3. With existing project write authorization, call `unity_agent_integrations_sync(apply=true)`.
   Keep automatic backups; inspect every target's status, hashes, backup path, and error,
   not only envelope `ok`. Synchronization must cover project `AGENTS.md`, the Cursor rule,
   `CLAUDE.md`, and each declared Skill under shared `.agents/skills/<skill-name>` and
   independent `.claude/skills/<skill-name>`. Expect three rule files plus two Skill directories per manifest entry. The existing Cursor rule filename
   remains `.cursor/rules/upilot-unity-mcp.mdc`; its managed content routes to the new Skills.
4. Run `python scripts/check_skill_pack.py --mode installed --root <SKILL_DIRECTORY>` for
   every installed Skill directory, using the checker from the core
   source `skills/upilot-mcp/scripts/check_skill_pack.py`. Confirm expected versions, project/port/
   package context, final hashes, and unchanged bytes outside rule managed blocks.
5. After the first successful synchronization and every installed check, collect the
   repeat-sync baseline below. Perform one actual complete synchronization again and
   compare that baseline, then repeat the read-only complete check. Require all declared
   targets to be `current`, with unchanged file content/timestamps and no new backups.
   Report completion only after these checks succeed; a read-only `current` result
   alone does not prove that an actual repeated synchronization performed no writes.

### Evidence baselines

Use read-only task-local snapshots; do not add a background watcher or permanent baseline
system. Keep two distinct comparison points:

- **Before the first apply:** record whether each of `AGENTS.md`, the Cursor rule and
  `CLAUDE.md` exists. For each existing, valid managed block, retain the raw prefix and
  suffix bytes or their separate SHA256 digests, including BOM and original newlines.
  Preserve parent-rule inheritance. If an existing file has no block, retain its original
  bytes and verify they remain intact when the installer appends the block. Record a
  missing file as missing; there are no previous outside bytes to compare. Malformed
  markers must fail through the existing synchronizer, not be repaired by hand.
- **After the first successful sync and installed validation, before the repeat apply:**
  record the relative file set, SHA256 and full-precision modification times for the three
  rule files, every installed Skill's managed files including each `.upilot-install.json`, and
  `.upilot/agent-integrations.json`. Compare exactly the same set after the repeated apply,
  detecting additions/removals as well as content or timestamp changes. Separately record
  and compare the directory list under `.upilot/backups/agent-integrations/`; an absent
  backup root is an empty list, not a reason to create it.

For Skill files, use the installer's managed-content filter, but explicitly include the
installation metadata in this evidence snapshot. Exclude Unity `.meta` files, Python
caches, lock files, staging directories and validation reports from the repeat-sync file
comparison; keep task reports outside managed Skill directories. Do not exclude managed
files merely because their extension resembles a report. Neither baseline replaces the
manifest-declared target check or the per-Skill installed validators.

If the required pre-apply evidence was not collected, report only the current consistency
that was actually verified. Do not retroactively claim outside-byte preservation or
unchanged timestamps. Unexpected differences require inspection, not a hand-edit of
generated outputs or an automatic retry that hides the evidence.

### Hash field interpretation

Only compare hashes with the same scope and algorithm:

| Field | Scope and comparison |
|---|---|
| `templateSha256` | Manifest plus the Agent template and each declared Skill/openai template, including their canonical relative paths and bytes. Compare with the same selected source's template set; this is not a hash of every distributed reference or script. |
| Rule target `beforeSha256`, `expectedSha256`, `afterSha256` | The complete rule file, including business content outside the managed block. Compare before/after with the expected candidate for that same target, not with another rule file. |
| Rule record `normalizedManagedSha256` | Only the managed block after newline normalization, removal of the `generatedAt` value and trailing-whitespace trimming. Compare normalized blocks, not raw whole-file bytes. |
| Skill `contentSha256` (also the Skill target's content hashes) | Filtered relative paths and file bytes under that Skill directory. The installer excludes `.upilot-install.json`, Unity `.meta` files and Python caches; compare using that same filter and ordering. |

A template hash alone cannot establish that all distributed resources are current.
Different business rules can give two rule files different full-file hashes without
managed-block drift. Equal Skill content hashes do not validate their excluded metadata:
check each installation's schema, `skillName`, version, `templateSha256` and `renderContext` separately,
including the intended project, endpoints and package version.

Instruction-only synchronization uses installation checks without triggering Unity
compilation. If C# or assembly code also changes, follow the separate correlated Unity
compile workflow and the project's targeted test policy.

The complete tools use the connected Unity project's actual installed UPM package,
not the Python Server/EXE's bundled templates. A Bridge without the new commands must
be upgraded; the Server never falls back to directly rewriting project files.
Use `unity_agent_integrations_check/sync` for the complete manifest-declared target contract.

When MCP is unavailable, report why and use the existing CLI with an explicit package
source and Unity project, preserving the same synchronization and verification sequence.
Run from the selected package's `skills/upilot-mcp` directory:

```bash
python scripts/install_upilot.py --integrations-only \
  --unity-project <PROJECT_ROOT> --upilot-dir <UPILOT_SOURCE> --dry-run --json
```

Remove `--dry-run` to apply. This mode synchronizes all declared project targets, without
changing UPM dependencies, Python environments or MCP client registrations. It cannot
be combined with `--skill-only` or user-level installation options. Normal installation
also synchronizes Agent rules; `--skill-only` continues to install only Skills.
For the final offline complete check, repeat the command with `--dry-run --json` and
require all declared targets to be `current`. The CLI is an explicit maintenance fallback,
not an automatic Server-side file-write fallback.
Port precedence is `--http-port`, project `.upilot/config.json` (`mcp.httpPort`), then
the template manifest default. Package version comes from the selected source's
`package.json`.

Synchronization holds `.upilot/agent-integrations.lock` using an OS byte-range lock
shared by C# and Python. Busy returns without overwriting anything. Previews never
create the lock or other files. Rule metadata is stored in `.upilot/agent-integrations.json`;
Skill metadata remains `.upilot-install.json` schema v2 and records the specific `skillName`, pack version, template/content hashes and render context. Legacy metadata is read only as migration evidence; it does not certify a new installation.
Generation timestamps alone do not cause rule rewrites or backups.

Each target is a separate transaction: validate all sources first, build a candidate
under `.upilot/agent-integration-staging/`, verify required backups, recheck the target
hash, replace, verify content and metadata, then remove rollback material. On failure,
restore that target and continue independent targets. Recovery material is retained if
rollback fails. Duplicate, one-sided or reversed managed markers and symlink/junction
paths fail closed. Results include per-target reasons, hashes, backup paths and errors;
partial failure is never reported as complete success. Historical backups are not
automatically deleted. Missing source, malformed markers, unsafe paths, busy locks,
backup failure, or verification failure leave the affected work incomplete: report
the exact targets and next action, never patch outputs to bypass the failure or
require the user to discover an omitted synchronization step.

There is no background template file watcher. Complete this synchronization inside the
authorized task; an isolated manual save does not schedule project updates.


## Retiring the previous Skill name

`upilot-unity-mcp` is a legacy installation name, not a sixth active Skill. A preview
reports any old `.agents/skills/upilot-unity-mcp` and
`.claude/skills/upilot-unity-mcp` directories as migration inputs without writing.
A real full synchronization retires them only after every new target verifies.

Retirement preserves the complete old directory, including customized files and Unity
metadata, in a verified backup under `.upilot/backups/agent-integrations/`. Unsafe or
changed paths, failed backups and partial new-target synchronization leave retirement
incomplete; never delete the old directory manually to make a check pass. Inspect the
separate `migrations` results as well as active `targets`. Repeating a completed sync
must not create another backup or alter managed content/timestamps.
