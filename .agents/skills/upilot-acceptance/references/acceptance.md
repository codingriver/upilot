# UPilot package acceptance

Paths below are relative to the confirmed repository root. Apply the root
[testing rules](../../../../AGENTS.md#testing-and-validation); this procedure does not expand the authorized scope.

## Native package acceptance

1. In the canonical `./Tests~/UPilotTest` project, submit `unity_upilot_acceptance_run` and keep the returned `taskId`, `lifecycleId` and `deadlineAt` together. Use `preflightOnly=true` for a synchronous, read-only preflight.
2. Poll that Task with `unity_task_status` until terminal under its original deadline. Submission `ok=true` acknowledges queueing. The background Task verifies project identity, checks captures, compiles, discovers/runs tests, and checks compile/Console errors. Retain the Unity `runGuid` and `compileRequestId` as they become available.
3. When the Task finalizes a report, retain its returned `artifact.path`, `artifact.bytes` and `artifact.sha256`. The writer uses `Logs/UPilot/Reports/Acceptance/<startedAt>_<requestId>/summary.json`.
4. Do not start a persistent capture around this workflow because ConsoleCaptureService self-tests require no live capture.

Use the exact selectors and narrow targeted acceptance required by the changed code and direct regressions. A full suite requires the explicit authorization in the repository root `AGENTS.md`. For documentation or Skill-only changes, select the source or installation checks for the edited files using the [maintenance procedure](../../upilot-development/references/template-maintenance.md#select-the-authoritative-source).

Retain original batch, compile, task and run identities and fixed deadlines. Follow the generic original-identity observation, bounded evidence projection, cleanup and deployment-freshness procedures in `skills/upilot-mcp/references/workflows.md`; this repository procedure does not replace them. Verify source identity, correlated current compilation, authoritative tests and cleanup before claiming acceptance. Unknown, skipped or unexecuted checks remain explicitly unverified.

## Observe work after a connection loss

When the same project reports Ready again in `unity_mcp_status`, compare its live `bootstrapReceipt.serverLifecycleId` with the acceptance Task's returned `lifecycleId`. For other work, use the live Server lifetime observed at submission if available. Bridge `sessionId` identifies the Bridge session. If either Server lifetime is unknown, leave continuity unverified.

- **Same Server lifetime.** After a Bridge reconnect or Unity Domain Reload, query the original Task, generic Operation or WriteBatch under its original deadline. A dispatched write with a missing reply still needs evidence from its owner.
- **New Server lifetime.** The new process starts with an empty queue. The old `taskId`, generic `operationId` and `writeBatchId` no longer resolve. Follow the original Unity run with `unity_test_results(runGuid=...)` or the original compile with `unity_compile_errors(compileRequestId=...)` while matching evidence is retained. For Flow or Console Capture, query `unity_flow_status(runId=...)` or `unity_console_capture_status(sessionId=...)` with the retained ID. A saved acceptance summary can establish the checks it recorded.

Use the dated logs to trace dispatch. If the original evidence cannot establish the outcome or resource cleanup, report each missing result as unknown. Preserve that uncertainty without reissuing the write or starting a replacement run.

## Project and endpoint selection

The canonical `<UPILOT_SOURCE>/Tests~/UPilotTest` remains the default; `<UPILOT_SOURCE>/Tests~/UPilotTest2022` is authorized only for the explicitly selected Unity 2022.3 targeted matrix. Use an alternate only when existing project business rules explicitly authorize it and the current task explicitly selects it. Establish its full absolute path and dedicated HTTP endpoint before connecting; verify `paths.unityProjectAbsolute` against that exact target before any target tool call. Stop on a mismatch or unknown identity; never infer authorization from a matching basename or automatically switch projects. Do not broaden the existing exact-path acceptance allowlist.

Prefer that project's native registered tools. When an authorized second endpoint is not
injected, use the existing Streamable HTTP clients rather than hand-writing JSON-RPC/SSE.
Read `skills/upilot-setup/references/client-configs.md` for the read-only `upilot_mcp.client_probe` handshake. A probe's
success is not proof that tools are injected into another AI client or that deployment is fresh.

For repository acceptance calls, reuse `upilotserver~/scripts/p0_acceptance_call.py` from
the confirmed source checkout. It supports only the exact repository `Tests~/UPilotTest`
and `Tests~/UPilotTest2022` roots; project names select these fixed paths, not arbitrary
same-named directories. Determine each HTTP port from that project's configuration.

Example, from the repository root with the existing Python server environment:

```powershell
python upilotserver~/scripts/p0_acceptance_call.py --project UPilotTest2022 --port <HTTP_PORT> --tool unity_mcp_status --args '{}' --output alternate-status.json
```

The script initializes through the MCP SDK, checks the connected absolute project path,
then proxies the exact tool through `unity_tool_call` and its existing permission gates.
It neither registers clients nor starts/restarts the Server. Missing source or Python/MCP
dependencies is a reported prerequisite, not permission to install them automatically.

- Keep `not_sent`, `sent_unknown` and `response_received` distinct. A timeout after
  dispatch leaves execution uncertain. Use the [connection-loss procedure](#observe-work-after-a-connection-loss)
  to select the evidence available for the original call.
- Stdout contains connection identity, selected status/test evidence and the immutable
  evidence path/bytes/SHA256, not the complete status payload. Interpret protocol `ok`
  separately from the business outcome and cleanup fields. Process identity summaries
  explicitly leave deployment freshness unverified.
- Evidence files remain under the selected project's `Logs/UPilot/Reports/Acceptance/Observations`; existing files are not
  overwritten. Credentials are redacted from parameters, results and output. Raw
  exception text and malformed argument text are omitted, not written to a traceback.
- Do not supply secrets through `--args`. The one-shot client rejects credential-bearing
  arguments and known Capture start/stop ownership workflows, including nested
  task/proxy calls. Use a native client with secure owner-token lifecycle handling for
  those workflows. This guard is not a sandbox for arbitrary reflection or user code.
- Use task-local read-only probes for this routing validation; do not start a full test
  suite merely to check a second endpoint.
