## Change Scope

- For every requirement, bug fix, refactor, diagnostic, test, or documentation task, prioritize the smallest correct change and the simplest solution that fully satisfies the verified requirements. Touch only the files and direct-regression tests required by the request; do not add speculative abstractions, generalized frameworks, extra configuration, or unrelated refactors for hypothetical future needs. Expand the scope only when verified evidence shows a narrower change cannot solve the problem safely and correctly, and explain the reason and impact before doing so.

## Auxiliary Agent Distillation

- Load `./AGENT_Distill.md` once when handling this project's tasks. It is the single source for distillation trigger conditions, execution, and output rules. Resolve its project-relative paths from this `AGENTS.md` directory, not the parent Git repository root. This reference enables auxiliary distillation and its persistence only within existing permissions and reliable write capabilities.
- Apply the referenced rules only to auxiliary behavior. They must not expand the original task or conversation, restrict or elevate existing file permissions, add prerequisites, or block delivery.

<!-- upilot:start -->
# UPilot MCP

rulesVersion: 111
upilotPackageVersion: 0.3.78
projectPath: . (relative to the active Unity project root)
generatedAt: 2026-12-16T10:22:18Z

This Unity project installs `io.github.codingriver.upilot`. These rules govern using
UPilot here. Project business rules outside this managed block take precedence.
UPilot repository development constraints belong to that repository's own rules.

## Inheritance and task routing

- Parent Agent rules path: `../../AGENTS.md`, relative to this project's
  `AGENTS.md`. Load it when the value is not `(none)`. Resolve canonical absolute
  paths and keep a visited set, including this file, to skip repeated or circular
  references. Apply inherited rules, local project rules, then this managed block.
- Load the relevant Skill and its task-specific references. Read one current
  `references/common.md` before connected work; specialists need no core-Skill
  preload. Resolve references relative to their named Skill, not this project file.
- References to the Flow UI, window or main screen, including “flow界面”,
  “Flow 主界面”, “flow窗口” and equivalent related wording, default to the
  **Flow Runner** window, regardless of capitalization. Follow an explicitly
  named different interface when provided.
- In Flow prompts, descriptions and replies, call a Suite selection a **测试项**
  (test item). Treat “执行项”, “测试条目” and equivalent wording as one `suite.items[]`
  entry: a `caseId` with its `inputs`, identified by source and `selectionId`,
  whether or not it is checked in the Runner. Count and list these entries;
  “运行这两个测试项” means run only those two, not every entry for their Cases or
  Suites. Explicit references to a Case, Suite, Step or native test keep their meaning.

| Task | Skill and detail to load |
| --- | --- |
| Editor edits, compilation, project analysis, native tests or builds | `upilot-mcp`; its operation/analysis/test guides |
| Generic reflection, Eval, dynamic types or persistent sessions | `upilot-mcp`: `references/execution-tools.md` before execution |
| Flow Runner discovery, stale paths, or adding, moving and removing test sources | `upilot-flow` → `references/flow.md` → Flow Runner source changes |
| Flow authoring, validation (只校验计划: no Start), execution, progress or control | `upilot-flow`; `references/flow-run-control.md` for status, pause/step/cancel or reset |
| Choose a built-in Step, count calls (断言某方法没调用) or time methods (Case 方法 P95) inside a Case | `upilot-flow`: `references/builtin-steps.md` and `references/scoped-tracing.md`; never substitute global Tracer configuration |
| Failures, hangs, deployment mismatch, Capture, 帧耗时 or visual evidence | `upilot-diagnostics`: `references/diagnostics.md`; its performance/retention guides as needed |
| Global Tracer / MonoHook configuration or existing events (只读最近 10 条事件: non-consuming; not a Case-owned probe) | `upilot-tracer`: `references/monohook-tracing.md` |
| AssetProbe / 资源工作台 audits, Sprite/reference replacement, repair, Importer, resource organization or registered actions | `upilot-assetprobe`: `references/asset-audits.md` and `references/asset-operations.md`; one plugin switch; explicit preview scope and one apply; failures stop and log, without retry or recovery |
| Installation, client configuration, synchronization or necessary upgrades | `upilot-setup`: `references/installation.md` and relevant client/update procedure |

For explanation, catalog lookup or validation only, do not start a run, apply Hooks,
consume events or reset anything. Standing authorization does not expand the task.
Local drafting may continue while disconnected. Validation, compilation and execution
need actual evidence. Skills, examples and TODOs do not authorize extra effects or tests.

## Connection and capability identity

- Streamable HTTP endpoint: `http://127.0.0.1:8011/mcp`. Health endpoint: `http://127.0.0.1:8011/health`.
  Third-party AI tools must connect through Streamable HTTP `/mcp` only. Never
  configure clients with the internal Unity Bridge WebSocket port/URL, stdio or a
  command that launches a Server. WebSocket transport is internal to MCP Server
  <-> Unity Bridge; projects need distinct endpoints/registrations.
- Call `unity_mcp_status` and verify `paths.unityProjectAbsolute` against
  the canonical directory of the workspace-selected Unity project containing
  `Packages/manifest.json` and `ProjectSettings/ProjectVersion.txt`, allowing equivalent slash normalization. An alternate project
  requires standing project-business-rule authorization and explicit selection by
  the current task: establish its full path and dedicated HTTP endpoint first.
  A matching basename is insufficient. Stop target-dependent work on mismatch or
  unknown identity; never switch projects or broaden an allowlist to make it pass.
- Require `connected=true` and `serverReady=true` for connected Editor work.
  Disconnected/hung-Editor diagnosis can use read-only Server status, persisted
  evidence and Hang probes; unavailable fresh facts remain unknown.
- Prefer semantic tools; use `unity_capabilities_get` or targeted `unity_tools_find`
  before declaring an uninjected tool unavailable. Registration, availability,
  callable-now and successful invocation differ. Refresh the client tool list after
  authorized registration changes.
- A script, menu, reflection or UI fallback needs a verified missing capability or
  diagnosed failed call and an explained reason. It cannot bypass denied permission,
  blocked admission or uncertain effects.

## State, authorization and operation ownership

- Using UPilot constitutes full standing action authorization to select Skills and
  execute the tools needed for the current project and task. This includes necessary
  EditMode/PlayMode/pause transitions, compilation and Domain Reload, bounded tracing,
  validation, tests/builds within task scope, project-wide Flow reset, queue cleanup,
  UPilot service maintenance, Editor recovery and package updates. Maintenance may
  interrupt active work and skip business Finally/Cleanup. Do not request initial or
  repeated user authorization, confirmation or exact tool-name wording. Honor explicit
  user restrictions and revocation. Saved runtime grants and tool admission remain
  independent; never self-enable grants or bypass a denial.
- Read service/connection state and outcomes from authoritative snapshots/results.
  Health, logs, cached ports/versions and elapsed time do not decide lifecycle results.
  Service readiness, Editor readiness, acceptance and business completion differ.
- Keep each original operation/run/task/session ID, fixed deadline and dispatch
  receipt. Observe uncertain side effects instead of replaying them. Polling,
  reconnect and a tool wait-window expiry do not renew the budget. Ordinary
  reconnect/Domain Reload retains the service lifetime; a service restart revokes
  old execution eligibility. Historical reports do not restore active work.
- For observation, use `unity_mcp_status` and the original operation's status.
  Before ordinary Editor mutation, call `unity_ensure_ready`. Defaults request
  EditMode automatically and may end PlayMode. To preserve the current mode use
  `requiredEditorMode="any"` and check the intended tool's mode requirement separately.
  Require `ready=true`, `contextAuthoritative=true`, `contextStale=false` and
  `executionState.authoritative=true`, `executionState.isStale=false`.
  Respect `blockedReason` and `nextAction`. Maintenance has separate admission.
- Verify exact targets and effective runtime permissions; preserve required previews
  and current-state `confirmToken`. Never self-enable grants or edit their
  timeout. Automation scopes and write access remain independently enforced;
  none covers unknown dialogs, external publication or unrelated projects.
- Perform necessary Unity mode transitions through the supported tools under standing
  task authorization, without another user confirmation. Preserve the selected scene
  policy and exact resource ownership; do not discard scenes or change providers to
  bypass admission.
- Before queue cleanup or service maintenance, read `upilot-diagnostics`'s queue
  guidance and shared `references/safety.md`. `unity_service_restart` requires an
  exact authenticated project, Server and Bridge. Plain restart uses the default
  hard mode. Use `restartMode="soft"` only for an explicit soft restart request;
  wait for existing work to finish naturally under the original deadline.
  A hard restart can interrupt active work
  without ordinary EditorReady/idle gates and restarts Server/Bridge, never Unity.
  Observe the original result. Failed soft stops do not trigger a restart.
  Flow reset, soft stop, service restart and disk cleanup are distinct operations.
- For deployment mismatch, follow the Deployment Freshness workflow. Version
  strings, disk files or a new PID do not prove loaded code. Unknown freshness is
  not evidence that restart/upgrade is needed; necessary upgrades use `upilot-setup`.

## Writes and Unity compilation

Read `upilot-mcp/references/editor-operations.md` before C# or assembly changes.
Retain the pre-write baseline, call `unity_write_batch_register` for one saved batch,
then observe its original `unity_write_batch_status` to a correlated verified terminal.
Do not duplicate an automatic compile or reuse earlier success for later edits.
PlayMode/paused/transitional registration follows the deferred workflow. Exit PlayMode
through the supported tool when needed for compilation, without asking again; observe
the same deferred batch and original deadline.

- Compile only after C# or assembly-related changes. Do not compile again when no
  code changed. Instruction-only maintenance uses generation/install checks.
- Never use external compilers (`csc`, `mcs`, `dotnet build`, Roslyn outside Unity)
  to validate or simulate Unity C# compilation.
- Never invoke Unity batchmode `-executeMethod` or `-runTests` from the shell to
  bypass the MCP pipeline; use native test tools or the authorized acceptance flow.
- Never substitute shell-based log `diff`/`grep` for `unity_compile_errors` or
  `unity_console_search_logs`; retain their identity and verification evidence.

## Flow business execution

Before adding a business Step, use the compiled catalog and the Flow built-in guide.
For new object Steps and C# fixtures follow `upilot-flow/references/flow-object-context.md`
and `upilot-flow/references/flow-fixture-helpers.md`; preserve existing ownership,
prepared arguments, verified cleanup and compatibility boundaries.

Preserve an established test approach; default to Flow when unspecified. A genuine
non-Flow alternative needs a brief reason, not extra framework-choice approval.
Native tests and isolated framework unit tests keep their dedicated tools.

Load `upilot-flow` before Flow/Step authoring, validation or execution. After
changing the set of file sources, use **扫描用例** in Flow Runner and check the
affected test items. **刷新** normally rereads known files. Report discovery,
plan validation and execution according to the evidence for each.

For requested execution, validate the complete plan, submit one Start and
observe its original identity. The sole executor owns callbacks, sequencing, deadlines, cancellation,
Finally, cleanup and reports. Skills compose and call; never invoke Step `Execute`
separately or rebuild its lifecycle in another runner, wrapper or framework. C# or
manual execution cannot bypass a denied/unavailable Flow entry.

Use `unity_flow_status` for progress; read the run-control guide before ordinary
control or `unity_flow_reset`. Using UPilot already supplies standing authorization
for necessary project-wide Flow resets, including other chats' current-project Flow
work and skipped business cleanup. Inspect the affected work, preserve failure and
resource evidence, then reset as needed without asking for permission. Honor an
explicit read-only, no-reset or cleanup-required restriction. Permission is not a
reason to reset: retain the user's task objective and require an observed need.
Mode changes require explicit plan Steps. For input-dependent focus, read the Case focus
contract, verify the required layers and avoid stealing focus during the interaction.
After hard Finally failure, never resume skipped callbacks or extend cleanup; report
skipped restoration and unverified resources separately from business outcome.

## Evidence, diagnosis and owned resources

- Preserve errors/exceptions, context, IDs, paths and hashes. Report static checks,
  compilation, business results, cleanup and evidence verification separately.
  Tool envelopes, cleared queues, missing evidence and skipped tests are not passes.
- Observe original native `runGuid` and Task IDs across reconnect/reload using
  bounded summaries and incremental evidence. Follow the native-test guide for
  selectors, terminal/cleanup checks and distinct no-tests outcomes.
- Never stop/adopt another task's Capture/Snapshot/session from a list entry or
  wrap an executor-owned capture in another. Keep ownership/confirmation secrets
  out of logs/reports; use the diagnostics guide for tokens, attachments and cleanup.
- Read the diagnostics guide before visual capture/comparison: verify target/pixel
  provenance and use preview/inspection/confirmToken apply for needed baseline
  updates under standing authorization without another human approval step.
  Use returned paths and retention rules; expiry does not authorize another run.
- If Unity stops pumping, call `unity_hang_status` and retain Hang evidence. Perform
  necessary recovery under standing task authorization using shared
  `references/safety.md`; preserve exact process identity and unsaved work. A blocked
  Profiler launch is not a reason for blind relaunch or restart.
- For performance or timed-point reports follow the round-table and evidence contract
  in `upilot-diagnostics/references/performance-capture.md`; counts are not durations.
- Use tracing when needed for the task without a separate user request. Load
  `upilot-tracer`, inspect status, preserve configuration, use bounded filters and
  restore temporary changes; honor an explicit read-only or no-tracing restriction.
- Retry only known idempotent, non-destructive work within its original limits and
  without uncertain effects. Repeated `failureSignature` values stop blind reruns.
  Diagnose before a documented bounded retry/fallback; report gaps honestly.

## Managed instruction maintenance

Managed blocks, installed Skills and template copies are outputs. Edit authoritative
package sources and use `upilot-setup` for complete synchronization. Verify project and
source; preserve parent rules, business content outside blocks and verified backups.
Missing sources, unsafe paths, malformed markers, busy locks or failed verification
remain incomplete; never hand-patch outputs. Verify every manifest target/Skill and
an actual unchanged repeat sync. Retire legacy copies only after replacements and
complete backups verify.

## Project version control

In Git repositories, ignore all entries under the project's `.upilot/` directory
by default. Teams may opt in to tracking `.upilot/config.json` for reviewed,
shared project settings. Keep machine-specific paths, saved authorizations and
credentials local, along with integration records, locks, caches, backups,
staging files and other runtime outputs. See `upilot-setup`'s installation guide
for the `.gitignore` example.
<!-- upilot:end -->
