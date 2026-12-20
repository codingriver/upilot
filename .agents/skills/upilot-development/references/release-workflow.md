# UPilot release runbook

## 1. Scope and authority

The sole release entry point is the GitHub Actions workflow **发布版本**
(`.github/workflows/prepare-release.yml`). Its downstream workflow is **Publish UPilot Python Server Release**
(`.github/workflows/publish-python-server.yml`). These workflows and their validation scripts define
actual behavior; this runbook explains how to operate and diagnose them. Repository release
authority and acceptance boundaries come from the root `AGENTS.md`, not from this document.
An explanation, status request, or failure diagnosis authorizes read-only investigation, not
dispatch, retries, source edits, tag changes, or Release changes.

Work from the repository root identified by Git (`git rev-parse --show-toplevel`), not a
machine-specific drive or checkout path. Unity Package Manager reads `package.json` from the
exact tag commit: updating it after creating the tag cannot correct an already tagged package.
The preparation workflow owns the version update, release commit and tag. CI/build
workspaces generate derived files without adding them to the release commit.

## 2. Before dispatch and release flow

1. Check `git status --short`, the current branch, `git fetch origin main --tags`, and the
   intended commits against `origin/main`. Confirm all intended changes are committed and
   pushed to `main`; leave unrelated working-tree changes out of the release. Do not edit
   `package.json` or `upilotserver~/pyproject.toml` manually to prepare a release.
2. Inspect remote tags (`git ls-remote --tags origin 'refs/tags/v*'`). Normalize a requested
   version to `vMAJOR.MINOR.PATCH`; if no number was requested, use the next patch after the
   highest existing version tag unless directed otherwise. A failed tag remains occupied even
   if no Release assets were published.
3. Inspect the non-publishing `UPilot Contract Quality` run for the exact main source commit C.
   Preparation checks the trusted run's identity and successful conclusion, waiting for the
   selected running attempt within the existing observation limit. It passes the run ID and
   attempt to the downstream workflow. Missing or unsuccessful CI blocks tag creation.
   Preparation does not start or rerun CI, download reports, or check their hashes.
4. If an `acceptanceRunId` was explicitly supplied, retain it and include it in the dispatch.
   Preparation checks the ID's format and writes it to the tag. The downstream workflow verifies
   the evidence before publication. Supplied invalid evidence must not be silently omitted or
   replaced with a local summary. See
   [optional release evidence](release-evidence.md) for the optional Unity evidence contract and the
   remaining end-to-end evidence validation limit in section 5 below.
5. Only when publication is authorized, dispatch from `main`:

   ```text
   gh workflow run prepare-release.yml --ref main -f version=<vMAJOR.MINOR.PATCH>
   ```

   If explicitly supplied, add `-f acceptanceRunId=<runId>` to that command. Preserve the
   resulting prepare run ID, its input version, and its `headSha`; do not infer its identity
   solely from the newest run in a list. A dispatch with an uncertain result must be observed
   before considering another dispatch.

The preparation workflow runs on Windows. Its sequence is: **confirm C's successful
CI run → synchronize and commit the package, Python metadata and lock versions as R → recheck
remote main/tag/Release → push R and tag → explicitly dispatch the downstream build**.
The release preparation commit contains only `package.json`, `upilotserver~/pyproject.toml`,
and `upilotserver~/uv.lock`. Version synchronization changes only the `upilot-mcp` root
project's version in `uv.lock` and preserves the resolved dependencies.
There is no release-commit difference gate, fresh candidate checkout, or old/new Git-tree
rendering. Before each push, a moved main or occupied tag/Release stops the run.
Preparation uses Python 3.11's standard library and Git/GitHub CLI.
If the branch push succeeds but the tag push or dispatch fails, inspect the original run, main,
tag and Release; do not automatically replay or alter them.

The downstream workflow verifies locked wheel installation and the source entry on Windows x64
and both macOS architectures for CPython 3.11–3.14. Before publication it verifies the pinned
CI attempt and both platform jobs, downloads their reports, checks their hashes and rechecks
the original run. It also verifies any supplied Unity evidence. Missing, expired or invalid
evidence stops publication after the tag has been pushed. The verification report includes
`timingsSeconds`. The workflow checks the synchronized versions on the tag and runs
`uv lock --check`. The release publishes `manifest.json` and the exact
`requirements-runtime.lock` shipped by UPM. `uv.lock` is tracked in the tag's source.
Reused CI evidence retains its original source identity.

Version-bound generation in this workflow does not require connecting to Unity or synchronizing
external projects. When separately modifying UPilot template sources or installed integrations,
follow [repository template maintenance](template-maintenance.md).

## 3. Monitor and verify the release

For each known run ID, use `gh run view <runId> --json status,conclusion,headSha,url`,
`gh run watch <runId> --exit-status`, and, for failures, `gh run view <runId> --log-failed`.
If an ID is not yet known, `gh run list --workflow prepare-release.yml --event workflow_dispatch`
can help locate candidates, but select by version, time, ref, and commit instead of assuming
the newest run is yours. Resolve the downstream run by tag/ref and verify its `headSha` equals
the commit reached by `git rev-parse 'vMAJOR.MINOR.PATCH^{commit}'`. Retain both run URLs.
Do not replay dispatch to obtain a result from an existing run.

Before reporting success, verify all of the following:

- Both preparation and corresponding downstream runs succeeded and identify the same tag
  and release commit.
- The tag versions match in the UPM manifest, Python metadata, and project lock. The published
  manifest reports update protocol 2 and binds the release commit and exact dependency lock
  size and SHA-256. Check both published assets, manifest.json and requirements-runtime.lock.
- All twelve platform and Python combinations passed the locked dependency installation,
  import probes and source entry checks. Report platform Unity execution separately.
- Older EXE users update the Unity package through Package Manager and prepare Python once.
  The historical release assets remain available by their original tags.

- Report Unity compile/EditMode/business acceptance separately, including whether it ran,
  its source identity and evidence coverage. Release packaging does not establish it.

If `gh release view <tag>` temporarily shows no assets, inspect that same Release by ID with
`gh api repos/<owner>/<repo>/releases/<release-id>/assets` and try a bounded recheck
for that same ID/tag. If assets still cannot be confirmed, say release verification
is incomplete. Do not publish again merely because one interface returned an empty list.

## 4. Failure diagnosis

Locate the failed step and its source commit first. For reused CI, read the preparation step's
run ID and attempt and the downstream `upilot-reused-quality-<R>` evidence, then inspect the
`upilot-quality-<os>-<C>` artifact from that exact CI run and attempt. For a standalone build's
full gate, use `upilot-build-quality-<R>`. Read the relevant CI/full-gate `quality.json` before
its `contracts.log`, `skill.log`, or documentation details. Preserve the run ID, source identity, failed step,
original error, and needed corrective action; redact tokens and other secrets from reports.
If no artifact exists, use the failed run's step logs and mark unavailable evidence clearly.
Download an identified artifact with `gh run download <runId> --name <artifact-name> --dir <output-dir>`;
use a dedicated output directory and never confuse files from separate runs.

| Symptom | Check first | Interpretation and boundary |
| --- | --- | --- |
| `UPILOT_ACCEPTANCE_PROJECT_MISMATCH` | Test fixture path, checkout root, actual project identity | Fix incorrect fixture inputs; retain the exact project allowlist. |
| `generated template artifact is stale` | Source template, rendering context and version, generated bytes and line endings | Distinguish stale content from LF/CRLF checkout changes; do not hand-edit generated output. |
| Linux succeeds, Windows fails | Matching source commits, Git attributes, checked-out file bytes | Linux success does not prove Windows checkout or build success. |
| `docs.registry` fails | Invalid or duplicate names, proxy handler gaps, documented Registry version | Diagnose the specific mismatch; do not change ToolStatus solely because of a generic hint. |
| `docs.todo-id` fails | Whether explicitly enabled, expected plan file, current check requirement | Do not fabricate a plan file or alter the check policy just to pass the gate. |
| Preparation passes, no Release | Exact downstream run(s), tag/ref and commit, failed step | A created tag alone does not prove publication. |
| Environment verification fails | Exact platform and Python job, locked pip output and source-entry result | Distinguish a missing wheel, install error, import failure or service entry failure. |
| Assets seem missing | Same Release ID asset API and expected asset names | Separate temporary observation differences from an actual missing upload; inspect the exact asset and its recorded digest. |
| Dispatch times out or its result is uncertain | Existing run IDs, tag and Release state | Observe existing state before any new authorized action; do not redispatch automatically. |

Classify failures as fixture/environment assumptions, check policy, generated-artifact drift,
or product defects based on the logs. Mark unsupported causes as unconfirmed. Do not remove
valid tests, weaken project identity, or disable required gates to make a run green.
Do not automatically delete, move, or recreate a failed remote tag, or overwrite a Release.
Any destructive recovery needs separate authorization; for an authorized new release, prefer
the next patch version. No diagnosis-only request authorizes repair or another release.

## 5. Optional checks and known evidence limitation

`docs.registry` and `docs.todo-id` are opt-in through `--enable-docs-registry`
and `--enable-docs-todo-id`. Use `--enable-docs-history` to check both
`docs.archive` and `docs.evidence`. The default run skips all four checks.
Do not substitute `--skip-docs` for those defaults: it skips other documentation checks too.
Do not label disabled, skipped, or `unknown` checks as passed or change `--docs-strict`
merely to obtain a green result. The CLI and workflow remain authoritative for the current
executed check set; these instructions do not change the gate implementation.

Optional Unity evidence remains optional when no run ID or tag marker is supplied. An
explicit run ID or tag marker triggers the trusted workflow evidence check even without
`--require-unity-summary`; malformed, conflicting or invalid claims fail the build.
The verifier retains workflow provenance, age, source identity, artifact hashes and required
results without comparing C and R. A real controlled Unity evidence path has
**not yet been validated end to end**. Do not claim
that it has, or substitute a local summary for controlled evidence.

## 6. Result report template

Report these fields, using **not checked**, **unknown**, or **failed** rather than guessing:

- Requested version and overall result: build succeeded, assets published, release fully
  verified, or incomplete/failed (state which).
- Preparation run ID/URL/conclusion and downstream run ID(s)/URL(s)/conclusions.
- Main source commit, tag commit, and matching downstream build commit.
- Unity Package Manager **Add package from git URL…** address. Once the tag is confirmed
  on the remote, show `https://github.com/codingriver/upilot.git#<tag>` with the exact
  tag in the push confirmation and final report. Keep the URL copyable and include it
  when downstream publication is pending or fails, with the publication status stated separately.
- Tag, UPM, Python and manifest versions, protocol, commit and lock SHA-256.
- Both expected release assets and results from every platform and Python matrix job.
- Documentation checks and Unity evidence actually executed, their identities and coverage.
- Failed step and confirmed cause, remaining unknowns, and any action requiring new authority.

Leave detailed fault history in the run artifacts and existing product backlog; do not
duplicate it as another release-status list in this runbook.
