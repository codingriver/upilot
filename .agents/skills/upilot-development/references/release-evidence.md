# Optional controlled Unity release evidence

Use this reference when supplying, collecting or diagnosing release evidence.
The [root release rules](../../../../AGENTS.md#release-workflow) own authorization;
the [release workflow](release-workflow.md) owns dispatch and monitoring procedure.
Paths below are repository-relative. Inspect the checked commit's workflow and
`upilotserver~/src/upilot_mcp/release_evidence.py` for the enforced contract.

## Optional input and trusted provenance

No acceptance run ID or tag marker means Unity evidence is optional and does not
block dispatch. An explicit `acceptanceRunId` or `UPilot-Acceptance-Run` tag marker
must be validated even without `--require-unity-summary`. Reject malformed,
conflicting or invalid claims; do not omit supplied evidence or substitute a local
summary to make the release pass.

The controlled workflow is **UPilot Unity Release Evidence**, defined in
`.github/workflows/unity-release-evidence.yml`. It runs from `main` on a self-hosted
Windows runner labeled `upilot-unity`, using environment `upilot-unity-acceptance`.
Collection needs a graphical desktop, the canonical Unity project matching the
checkout and the matching candidate Server actually loaded. `UPILOT_MCP_URL`
selects its HTTP `/mcp` endpoint. Reading this reference or preparing a release does
not itself request a new Unity evidence run.

For a supplied run, verify the same repository and head repository, the exact
workflow path, `main` branch, `workflow_dispatch` event, completed status and success
conclusion. The evidence must be no older than seven days and cannot be more than
five minutes in the future. Retain the run ID, source commit, artifact identity,
bytes and hashes; do not pick an unrelated latest run.

Download that run's `upilot-unity-release-evidence` artifact to a dedicated directory.
Its `summary.json` and `evidence.json` must satisfy the verifier's schema, identity
and SHA256/byte checks. A local `alpha`/v1 summary or another workflow's similarly
named artifact does not establish trusted evidence.

## Source and coverage

Record the evidence's actual source commit C and the release source R separately.
There is no release-commit difference gate or required parent relationship between
them. Evidence for C does not establish Unity acceptance of R. Keep workflow
provenance, age, source identity, artifact hashes and required-result checks.
The full source inventory includes the version files. The release workflow writes the supplied
run ID to the local tag, then downloads and verifies the evidence before pushing or publishing.
The verification log records the run and source identities and the summary's size and hash.

Release preparation commits only `package.json`, `upilotserver~/pyproject.toml`,
and `upilotserver~/uv.lock`. The lock change is limited to the `upilot-mcp` root
project's version.
CI/build workspaces generate derived Skill files without
committing those outputs. This generation does not compare old and new commits.

## Collection and result boundaries

`upilotserver~/scripts/collect_release_evidence.py` uses the official bounded
acceptance workflow and these required fixture identities:

- `CodingRiver.UPilot.Tests.UPilotAssetMutationContractTests`
- `CodingRiver.UPilot.Tests.UPilotScreenshotRenderTests`
- `CodingRiver.UPilot.Tests.UPilotWindowInputContractTests`

Require actual matches and passing test results with no skipped tests, trustworthy
correlated compilation/error verification, unchanged source and verified cleanup.
Missing summaries, zero matches, invalid hashes, unknown compilation or incomplete
cleanup are failures, not evidence to waive. Preserve the original task/run IDs.
On timeout, cancellation or connection failure, the collector requests cancellation
at most once and observes cleanup within its bound. If connection is unavailable,
record cleanup as unverified; never automatically start acceptance again.

Keep local verifier regression results separate from real controlled Unity runs.
The existing record has not established the optional controlled Unity evidence path end to end;
do not claim this coverage without new matching workflow evidence. Packaging,
publication and native Unity acceptance remain separately reported results.
