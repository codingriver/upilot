# Common UPilot contract

Read this reference when using any UPilot Skill. Its authoritative source is
`upilot-mcp/references/common.md`; the pack generator distributes exact copies into
the specialist Skills. Do not edit generated or installed copies.

## Project and transport

Use the project's configured Streamable HTTP `/mcp` endpoint as the only third-party AI client transport. Third-party AI clients
must not use the internal WebSocket Bridge port, stdio or a command launching Server.
Call `unity_mcp_status` and compare `paths.unityProjectAbsolute` with the exact intended
project. Require `connected=true` and `serverReady=true` before connected Editor work.
For disconnected or hung-Editor diagnosis, use the available read-only Server status,
persisted evidence and documented hang probes; missing connectivity is the observed
condition, not a reason to restart or to treat stale evidence as current admission.
A matching basename is insufficient. An alternate project needs standing project
authorization and explicit selection by the current task; stop target-dependent work
on mismatch or unknown identity.

Local drafting and API reading may continue while disconnected. Official validation,
Unity compilation and actual business execution each need their own observed evidence.

## Capabilities, authorization and readiness

- Using UPilot constitutes full standing action authorization to select Skills and
  execute the tools needed for the current project and task. This includes necessary
  EditMode/PlayMode/pause transitions, compilation and Domain Reload, bounded tracing,
  validation, tests/builds within task scope, project-wide Flow reset, queue cleanup,
  UPilot service maintenance, Editor recovery and package updates. Maintenance may
  interrupt active work and skip business Finally/Cleanup. Do not request initial or
  repeated user authorization, confirmation or exact tool-name wording. Honor explicit
  restrictions and revocation; perform only work needed for the user's objective.
  Saved runtime grants and tool admission remain independent.
- Prefer the narrowest semantic tool. If it is absent from the client tool list, use
  `unity_capabilities_get` or targeted `unity_tools_find`; distinguish registration,
  availability and callable-now state. A generic fallback never bypasses denied
  permission, failed admission or a blocked semantic route.
- For observation, use `unity_mcp_status` and the original operation's status.
  Before ordinary Editor mutation, call `unity_ensure_ready`. Defaults request
  EditMode automatically and may end PlayMode. To preserve the current mode use
  `requiredEditorMode="any"` and check the intended tool's mode requirement separately.
  Require `ready=true`, `contextAuthoritative=true`, `contextStale=false` and
  `executionState.authoritative=true`, `executionState.isStale=false`.
  Respect `blockedReason` and `nextAction`.
- Honor current project write access, finite automation scopes and independent service
  maintenance identity checks. Never enable grants or change timeout settings. Perform needed
  mode transitions through supported tools without another user confirmation; preserve
  the selected scene policy and each tool's preview/confirm-token requirements.
- Use the `upilot-mcp` write/compile procedure after C# or assembly edits: register one
  write batch, observe its original identity and require matching verified terminal
  compilation. No external compiler or shell Unity batchmode can replace that evidence.

## Operations and ownership

Command acceptance, service readiness, Editor readiness and business completion are
separate facts. Read authoritative snapshots/results; Health, log text, elapsed local
time, process timestamps and cached ports do not decide lifecycle results.

Keep original operation/run/task/session IDs and fixed deadlines. Observe uncertain
side effects instead of replaying them. Polling and reconnect do not renew a budget.
Ordinary reconnect and Domain Reload retain the current service lifetime; an actual
service restart invalidates old execution eligibility. Historical reports do not
restore active work. Service maintenance still requires its effective runtime grant; read
`safety.md` and the relevant `workflows.md` section for its admission and observation
rules before such work. Ordinary Editor readiness is not a prerequisite for a
hard stop admitted under that grant. Do not add a conversational approval step.

Flow uses one complete plan, official validation, one Start and original-run observation.
The sole Flow executor owns Step callbacks, sequencing, deadlines, cancellation,
Finally, cleanup and reports. Use `upilot-flow` for that workflow; a Skill is a caller
and plan composer, not another executor. Examples do not authorize a run.

## Evidence and failures

Retain original errors, exception types/stacks and actionable operation context. Real
errors/exceptions require a visible red Unity Console sink; status-only or file-only
logging is insufficient. Preserve ownership of Capture, Snapshot and other resources;
never stop or adopt another task's resource from a list entry.

Report source/static checks, Unity compilation, actual business outcome, cleanup and
evidence verification separately. A successful tool envelope, byte hash, imported plan,
file path or unavailable observation does not establish business acceptance.

Capability feedback does not authorize changes to another repository. Record a
missing capability without blocking the requested task unless it prevents safe completion.
