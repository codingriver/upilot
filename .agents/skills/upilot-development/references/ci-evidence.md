# Repository CI checks and evidence

Use this reference for source-quality failures and script selection. Paths are
repository-relative. Read the source and failed run's actual command before
running a check; this map does not authorize release, a full suite or service changes.

## Manual Tests

The manual **Tests** workflow (`.github/workflows/quality-check.yml`) runs
`upilotserver~/scripts/check_release_quality.py` on Windows and Ubuntu. It runs its explicit
`CONTRACT_TESTS` pytest selection, the source Skill checker and public tool inventory,
then records source identity before/after and applicable documentation/Unity-evidence
results. Do not replace missing test paths with silent skipping or broaden it to `pytest tests`.

Tests also checks locked wheel installation, `pip check`, import probes and the source entry's
`--version` on Windows x64, macOS Intel and macOS Apple Silicon for Python 3.11–3.14. Windows
uses four jobs. Each macOS architecture groups 3.11 with 3.12 and 3.13 with 3.14. Use the
job and per-version step logs to verify all twelve combinations for the tested commit.
Release uses its own version, lock and asset checks and runs independently of Tests.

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
changes the destination. Tests artifacts are `upilot-quality-<os>-<commit>`. For historical runs
that gated release on CI, use the recorded run and attempt with `upilot-reused-quality-<R>`
or `upilot-build-quality-<R>` as applicable. Correlate evidence to its actual run and source.
GitHub artifacts and registered local evidence have separate retention policies.

## Choose repository scripts by behavior

| Script family | When to use / boundary |
| --- | --- |
| `p0_acceptance_call.py` | Existing exact-project HTTP client for a specific official tool; inspect endpoint/project and preserve original observations |
| `flow_test_inventory.py`, `flow_test_acceptance.py` | Requested inventory or selected Flow acceptance; resume observes the existing receipt without another start |
| `run_smoke_tests.py` and `Tests~/SmokeTests.json` | Requested module smoke. Default is all layers, so choose explicit layers/scope when narrower validation is authorized |
| Other `p0_*` / `p1_*` scenario scripts | Historical specialized acceptance, not daily defaults. Read fixed endpoints, selectors, mode changes, Capture ownership and cleanup before reuse; examples include `p1_compile_overlap.py` and `p1_profiler_acceptance.py` |
| `deploy/write_python_release.py` | Verify the shipped runtime lock against the locked export and stage the release manifest and lock |

For actual release operations and optional controlled Unity evidence, read
[the release workflow](release-workflow.md). Record Tests results with their own run and
source commit when reporting them alongside a release.
