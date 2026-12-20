---
name: upilot-development
description: Develop and maintain the UPilot repository itself. Use for architecture diagrams of UPilot source or designs (多维图谱分析、多维分析), Unity package changes, contracts shared by the Unity Bridge and Python MCP Server, internal tests, canonical-project acceptance, Agent/Skill source maintenance, releases and release diagnosis. Ordinary work in a Unity project using UPilot belongs to the distributed UPilot Skills.
---

# UPilot repository development

This directory is the repository-owned source for this Skill. It is not a generated
consumer Skill or part of the distributed Skill manifest. Keep it in this
repository; do not install copies into the acceptance projects.

Resolve the repository root from this Skill's location (`../../..`) and verify the
checkout before operating. [Root AGENTS.md](../../../AGENTS.md) owns development
constraints and authorization; this Skill routes to those rules without replacing them.
All unlinked paths below are relative to that repository root.

## Select the development contract

Use the [module index](references/contract-index.md) to locate the owning Skill, code, tests and public guide. Check [contract maintenance](references/contract-maintenance.md) when changing behavior, migrating existing decisions or finding a gap. For a change spanning assemblies, trace the [architecture](references/architecture.md) and [wire contract](references/cross-endpoint-protocol.md).
Read [collaboration rules](references/agent-collaboration.md) when coordinating agents.

For Unity changes consult the relevant [threading](references/editor-threading.md), [window UI](references/editor-ui.md), [compatibility](references/unity-compatibility.md), [logging](references/logging.md), [storage](references/storage-and-evidence.md) or [configuration](references/configuration.md) contract.

## Before editing code

For any code addition, edit or deletion, including temporary diagnostic changes,
scripts and tests, check the applicable development documentation for the expected
behavior, conditions and acceptance criteria. Make the smallest change supported
by those agreements and the user's explicit decisions. Record documentation gaps
in the feature's TODO and defer only the work that depends on a user decision.
Apply the same boundary to test expectations. Include actual issues, verification
and any unresolved TODO references in the handoff, or state “本次未发现问题”.
Follow the [repository rule on code changes](../../../AGENTS.md#所有代码变更必须以开发文档为依据).

## Choose the relevant procedure

- For multidimensional analysis of a repository directory, feature, class, entry method,
  proposal or technical document, follow the [architecture diagram procedure](references/architecture-diagrams.md).
- For changes to Bridge readiness, Editor snapshots, compile evidence or WriteBatch lifetime,
  trace both endpoints with the [code and test map](../upilot-acceptance/references/validation-map.md#unity-and-server-state).
  For Python Server implementation, dispatch, logging and permitted state files, use
  [upilot-server-development](../upilot-server-development/SKILL.md).
- For implementation or tests, read the relevant root rules and use
  [module-to-validation mapping](../upilot-acceptance/references/validation-map.md) to locate current
  tests. Keep the requested change and direct regressions together.
- For CI failures, source-quality checks or repository script selection, read
  [CI checks and evidence](references/ci-evidence.md). Retain the failed run and
  source identity; a local targeted pass is not a remote CI or release result.
- For native package acceptance, follow [package acceptance](../upilot-acceptance/references/acceptance.md). The default
  is `Tests~/UPilotTest`; the Unity 2022.3 project requires explicit selection and
  exact project/endpoint verification. Read project-local rules when operating there.
- Before changing or running asynchronous Unity paths, read
  [asynchronous test safety](references/async-testing.md); inspect the actual continuation
  chain and use the narrowest related tests.
- For Agent or Skill edits, locate the [authoritative source](references/template-maintenance.md#select-the-authoritative-source).
  Validate repository development Skills in place. For distributed content, complete
  generation, synchronization and installed validation with [upilot-setup](../../../skills/upilot-setup/SKILL.md).
- For Flow execution-cost changes or requested measurements, use
  [the focused comparison procedure](../upilot-flow-development/references/execution-cost.md).
- For release requests, monitoring or diagnosis, read
  [the release workflow](references/release-workflow.md) and the root release rules.
  When controlled Unity evidence is supplied or requested, read
  [the evidence contract](references/release-evidence.md).
  Development or acceptance does not itself authorize publication.

## Complete the authorized change

Keep internal Unity tests and fixtures in `Tests~/UPilot.Tests`, not in the
production package or duplicated project `Assets` trees. Keep Python tests in
`upilotserver~/tests`. Discover exact current fixture/method identities before
running; historical file counts and passing reports do not define today's selection.

Use [upilot-mcp](../../../skills/upilot-mcp/SKILL.md) for correlated Unity compilation
and native tests, [upilot-flow](../../../skills/upilot-flow/SKILL.md) for Flow business
plans, and [upilot-diagnostics](../../../skills/upilot-diagnostics/SKILL.md) for failures.
Reuse the official tools and existing repository clients; do not add a replacement
runner. If acceptance loses its connection, follow the original work according to
the [Server lifetime in the handshake receipt](../upilot-acceptance/references/acceptance.md#observe-work-after-a-connection-loss).
Default to targeted validation. Do not expand to a full suite, switch projects,
restart Unity/services or alter providers merely to make validation pass.

Report implementation, static checks, Unity compilation, executed tests, cleanup
and unverified coverage separately. Inspect the input inventory behind
`sourceUnchanged`: `upilotserver~/src/upilot_mcp/source_identity.py` includes the
shared `Tests~/UPilot.Tests` package under scope v3, without hashing whole Unity
test-project caches or reports. Compare like scopes and retain their inventories;
matching source hashes do not prove import, compilation or live deployment.
