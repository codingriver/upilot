# UPilot release runbook

## 1. Scope and authority

The sole release entry point is the GitHub Actions workflow **发布版本**
(`.github/workflows/prepare-release.yml`). It prepares the version and assets, pushes the tag,
and creates the GitHub Release in one run. The separate manual **Tests** workflow covers
contract tests and the Python runtime matrix. Release runs are independent of Tests.
The root `AGENTS.md` defines release authorization. Explanations, status requests and diagnosis
authorize read-only investigation.

Work from the repository root identified by Git (`git rev-parse --show-toplevel`), not a
machine-specific drive or checkout path. Unity Package Manager reads `package.json` from the
exact tag commit: updating it after creating the tag cannot correct an already tagged package.
Pushing a Git tag directly makes its source available to Unity Package Manager.
GitHub Release assets are produced by **发布版本**, which has only a manual trigger.

## 2. Before dispatch and release flow

1. Check `git status --short`, the current branch, `git fetch origin main --tags`, and the
   intended commits against `origin/main`. Confirm all intended changes are committed and
   pushed to `main`; leave unrelated working-tree changes out of the release. Do not edit
   `package.json` or `upilotserver~/pyproject.toml` manually to prepare a release.
2. Inspect remote tags (`git ls-remote --tags origin 'refs/tags/v*'`). Normalize a requested
   version to `vMAJOR.MINOR.PATCH`; if no number was requested, use the next patch after the
   highest existing version tag unless directed otherwise. A failed tag remains occupied even
   if no Release assets were published.
3. If an `acceptanceRunId` was explicitly supplied, include it in the dispatch. The workflow
   writes the run ID to the local tag and validates its provenance, source and artifact before
   pushing. See [optional release evidence](release-evidence.md).
4. Only when publication is authorized, dispatch from `main`:

   ```text
   gh workflow run prepare-release.yml --ref main -f version=<vMAJOR.MINOR.PATCH>
   ```

   If explicitly supplied, add `-f acceptanceRunId=<runId>` to that command. Preserve the
   resulting run ID, input version and `headSha`. Correlate uncertain results with the existing
   run, tag and Release before considering another dispatch.

The Windows workflow prepares release commit R from the dispatched main commit, creates the
local annotated tag, and verifies any supplied Unity evidence. The release commit contains only
`package.json`, `upilotserver~/pyproject.toml` and `upilotserver~/uv.lock`. The lock change is
limited to the `upilot-mcp` root project's version, preserving the resolved dependencies.
The root release rules prohibit a release-commit difference gate or candidate tree comparisons.

Before pushing, the workflow generates Skill outputs in the build workspace, checks the lock
with `uv lock --check`, and compares the locked runtime export with the lock shipped by UPM.
The asset writer checks the version fields and update protocol and binds `manifest.json` to R
and the exact `requirements-runtime.lock` bytes. The workflow installs the pinned `uv` tool.
After rechecking remote main and target availability, it atomically pushes main and the tag
and publishes the two assets. If publication fails after the push, the tag stays occupied.

Version-bound generation in this workflow does not require connecting to Unity or synchronizing
external projects. When separately modifying UPilot template sources or installed integrations,
follow [repository template maintenance](template-maintenance.md).

## 3. Monitor and verify the release

For the release run ID, use `gh run view <runId> --json status,conclusion,headSha,url`,
`gh run watch <runId> --exit-status`, and, for failures, `gh run view <runId> --log-failed`.
If an ID is not yet known, `gh run list --workflow prepare-release.yml --event workflow_dispatch`
can help locate candidates. Match version, time, ref and source commit. The run's `headSha`
identifies the dispatched source. Use the workflow log and the peeled remote tag to identify
R. Retain the run URL and observe that run through its terminal state.

Before reporting success, verify all of the following:

- The release run succeeded, and the remote tag resolves to the release commit R.
- The tag versions match in the UPM manifest, Python metadata, and project lock. The published
  manifest reports update protocol 2 and binds the release commit and exact dependency lock
  size and SHA-256. Check both published assets, manifest.json and requirements-runtime.lock.
- Older EXE users update the Unity package through Package Manager and prepare Python once.
  The historical release assets remain available by their original tags.

- Report manual Tests and Unity compile/EditMode/business acceptance separately with their
  source identities and evidence coverage. Release packaging establishes only the release checks.

If `gh release view <tag>` temporarily shows no assets, inspect that same Release by ID with
`gh api repos/<owner>/<repo>/releases/<release-id>/assets` and try a bounded recheck
for that same ID/tag. If assets still cannot be confirmed, say release verification
is incomplete. Do not publish again merely because one interface returned an empty list.

## 4. Failure diagnosis

Locate the failed step and its source commit first. Preserve the run ID, source identity,
failed step, original error and needed corrective action. See [CI checks and evidence](ci-evidence.md)
for manual Tests and historical release reports. Redact secrets from diagnostic reports.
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
| Tag pushed, no Release | Publish step of the release run, tag and commit | Report the confirmed tag and incomplete publication separately. |
| Lock or asset validation fails | Version check, `uv lock --check`, locked export or asset writer | Identify which check failed before the push. |
| Assets seem missing | Same Release ID asset API and expected asset names | Separate temporary observation differences from an actual missing upload; inspect the exact asset and its recorded digest. |
| Dispatch times out or its result is uncertain | Existing run IDs, tag and Release state | Observe existing state before any new authorized action; do not redispatch automatically. |

Classify failures as fixture/environment assumptions, check policy, generated-artifact drift,
or product defects based on the logs. Mark unsupported causes as unconfirmed. Do not remove
valid tests, weaken project identity, or disable required gates to make a run green.
Do not automatically delete, move, or recreate a failed remote tag, or overwrite a Release.
Any destructive recovery needs separate authorization; for an authorized new release, prefer
the next patch version. No diagnosis-only request authorizes repair or another release.

## 5. Optional checks and known evidence limitation

Manual Tests preserves the default contract and documentation checks described in
[CI checks and evidence](ci-evidence.md). When supplied, Unity evidence is verified separately
against its checked source commit. A real controlled Unity evidence path has **not yet been
validated end to end**. See [optional release evidence](release-evidence.md) for coverage.

## 6. Result report template

Report these fields, using **not checked**, **unknown**, or **failed** rather than guessing:

- Requested version and overall result: build succeeded, assets published, release fully
  verified, or incomplete/failed (state which).
- Release run ID, URL and conclusion.
- Dispatched source commit, release commit and confirmed tag commit.
- Unity Package Manager **Add package from git URL…** address. Once the tag is confirmed
  on the remote, show `https://github.com/codingriver/upilot.git#<tag>` with the exact
  tag in the push confirmation and final report. Keep the URL copyable and include it
  when publication is pending or fails, with the publication status stated separately.
- Tag, UPM, Python and manifest versions, protocol, commit and lock SHA-256.
- Both expected release assets, along with any independently executed Tests and Unity evidence.
- Failed step and confirmed cause, remaining unknowns, and any action requiring new authority.

Leave detailed fault history in the run artifacts and existing product backlog; do not
duplicate it as another release-status list in this runbook.
