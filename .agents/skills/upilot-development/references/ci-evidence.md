# Repository CI checks and evidence

Use this reference for source-quality failures and script selection. Paths are
repository-relative. Read the source and failed run's actual command before
running a check; this map does not authorize release, a full suite or service changes.

## Fixed source-quality gate

`upilotserver~/scripts/check_release_quality.py` is run by the two-platform
`.github/workflows/quality-check.yml` and remains the full fallback for standalone
`publish-python-server.yml` runs without release-preparation evidence. It runs its explicit
`CONTRACT_TESTS` pytest selection, the source Skill checker and public tool inventory,
then records source identity before/after and applicable documentation/Unity-evidence
results. Do not replace missing test paths with silent skipping or broaden it to `pytest tests`.

For the normal `prepare-release.yml` path, `verify_release_ci.py --status-only` pins
one successful trusted main-branch CI run and attempt for source C using GitHub run metadata.
Preparation commits only `package.json`,
`upilotserver~/pyproject.toml`, and `upilotserver~/uv.lock`. The lock change is
limited to the `upilot-mcp` root project's version. There is no release-commit
difference gate or fresh candidate checkout. CI/build workspaces generate derived Skill
files and Agent documentation without committing them. The downstream build validates
the pinned attempt, both platform jobs and their source-bound reports and hashes.
The full contract selection is not rerun on release commit R.
Preserve the distinction between CI results on C and Python environment and source-entry verification
on R; reused evidence does not prove tests ran on R. Partial or invalid reuse
inputs fail; a build with no reuse inputs uses the full original gate.

Release preparation uses the standard library without importing the Server package
entrypoint or installing runtime dependencies. The downstream verifier fetches independent
attempt/job/artifact metadata concurrently, checks the downloaded reports and hashes, and
rechecks the original attempt. Its report includes phase timings.

| Current selected contracts | Purpose |
| --- | --- |
| `test_acceptance_compact_shader`, `test_acceptance_task_arguments` | Correlated native-test results, selector/task arguments, original run and cleanup evidence |
| `test_v02_contracts`, `test_source_runtime_contract` | Tool/proxy schema, dispatcher context and source/runtime handshake |
| `test_editor_execution_state_v2`, `test_write_batch_rounds` | Ordered compile facts and shared-round identity |
| `test_asset_transfer_batches`, `test_operation_artifact_contract` | Asset dispatch and declared attachment boundaries |
| `test_console_evidence`, `test_console_capture_tools`, `test_flow_busy_intent` | Capture ownership, retained evidence and bounded cleanup observation |
| `test_flow_ci`, `test_flow_test_acceptance`, `test_flow_test_inventory`, `test_operation_flow_plan`, `test_operation_flow_fixture_wire` | Flow start/observation, source/assembly selection and native plan wire contracts |
| `test_execution_tools`, `test_snapshot_tools` | Execution arguments and bounded Snapshot observation |
| `test_release_contracts`, `test_status_source_identity` | Gate failure propagation, version synchronization, artifact hashes, trusted evidence and source identity |
| `test_skill_tool_examples` | Marked Skill examples validated against actual public MCP argument schemas, without tool execution |

This selection follows the authorized Python consolidation. It is not equivalent
coverage of the deleted historical suites. Prefab mutation, scene summary and
Unity selector behavior retain native/Flow validation selected through
[validation-map.md](../../upilot-acceptance/references/validation-map.md); a Python release gate cannot prove them.
When changing this list, inspect current tests and run collection to detect removed
or renamed selectors. Do not reconstruct hundreds of old assertions merely to
preserve historical counts.

`docs.registry` and `docs.todo-id` remain opt-in. Use `--enable-docs-history`
to include historical archive and evidence files in checks and input snapshots.
`--skip-docs` skips the documentation
checks, while the non-documentation gates still run. Preserve existing `--docs-strict` and optional-evidence policy. Never
label disabled, skipped or unknown checks as passed. Full gate execution is useful
for a requested CI/release check; ordinary edits use narrow affected pytest nodes.

Default evidence lives under `Logs/UPilot/Reports/Quality/quality-<id>/`:
`quality.json` and its SHA256 sidecar describe `contracts.xml`, `contracts.log`,
`skill.log`, `tools.json`, selected tests and source identities. Explicit `--output`
changes the destination. Full CI artifacts are `upilot-quality-<os>-<C>`. The preparation
log records the pinned CI run and attempt. The downstream release stores the verified evidence
in `upilot-reused-quality-<R>`. A standalone full build gate uses `upilot-build-quality-<R>`.
Correlate each artifact to its run and source rather than a similarly named directory.
Runtime retention applies to registered local evidence; GitHub artifact retention is separate.

## Choose repository scripts by behavior

| Script family | When to use / boundary |
| --- | --- |
| `p0_acceptance_call.py` | Existing exact-project HTTP client for a specific official tool; inspect endpoint/project and preserve original observations |
| `flow_test_inventory.py`, `flow_test_acceptance.py` | Requested inventory or selected Flow acceptance; resume observes the existing receipt without another start |
| `run_smoke_tests.py` and `Tests~/SmokeTests.json` | Requested module smoke. Default is all layers, so choose explicit layers/scope when narrower validation is authorized |
| Other `p0_*` / `p1_*` scenario scripts | Historical specialized acceptance, not daily defaults. Read fixed endpoints, selectors, mode changes, Capture ownership and cleanup before reuse; examples include `p1_compile_overlap.py` and `p1_profiler_acceptance.py` |
| `deploy/write_python_release.py` | Verify the shipped runtime lock against the locked export and stage the release manifest and lock |

For actual release operations and interpreting optional controlled Unity evidence,
read [the release workflow](release-workflow.md). Preserve prepare/build
run IDs, record the Python matrix checks, and verify the published manifest and runtime lock.
