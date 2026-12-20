---
name: upilot-setup
description: Install or configure UPilot and MCP clients, synchronize project Agent rules and the manifest-declared UPilot Skills, verify deployment identity, and perform coordinated UPilot package upgrades needed by the task. Use for setup, client registration, managed-integration drift or migration; routine Editor operations belong to upilot-mcp and failure investigation to upilot-diagnostics.
---

<!-- Generated from SKILL.md.template. Do not edit SKILL.md directly. -->

# UPilot Setup

Read `references/common.md`, then `references/installation.md` for installation,
Agent/Skill synchronization or migration. Use `references/client-configs.md` for
client registration. The configured project endpoint is `http://127.0.0.1:8011/mcp`, with health
at `http://127.0.0.1:8011/health`; never expose the internal Bridge port as a client endpoint.

## Install and synchronize from the package source

Verify the intended project, authorized write scope and actual installed UPM template
source. Use the official complete integration tools. The pack manifest declares all
distributed Skills. Inspect every declared target, versions, context and hashes rather
than a hard-coded target count or only envelope `ok`.

Managed rules, installed Skills, copied shared references and generated entrypoints
are outputs. Edit authoritative package templates/resources, then generate, validate,
synchronize and validate every installed target. Preserve business rules, parent
inheritance and bytes outside managed blocks. Unverifiable/customized targets require
verified backups. A missing source, unsafe path, malformed block, busy lock or failed
verification leaves that target incomplete; never hand-patch an output to bypass it.

The old `upilot-unity-mcp` Skill directories are migration inputs. Retire them only
after all new targets verify successfully, preserving complete verified backups.
A repeat synchronization must preserve the managed file set, bytes, precise timestamps
and backup inventory; an isolated read-only current result does not prove that.

## Client and package lifecycle

Each Skill uses the same project MCP service; no extra service or client registration
is needed just because the package contains multiple Skills. Keep distinct endpoints
and registration names when multiple Unity projects run concurrently.

For UPilot package upgrades needed by the current task, read `references/workflows.md`
(UPilot Package Update) and `references/safety.md`. Use `unity_upilot_update` with one
fixed update ID and exact target identities; observe the original result after
reconnect. Accepted, a new PID or a changed package file is not completion. Unknown
freshness alone does not justify a restart. Verify the connected project and service identities.

Instruction-only changes require generation/install checks, not a new Unity compile.
Changes to C# or assembly code require the separate correlated Unity compile workflow.
Use `upilot-diagnostics` to investigate failures and `upilot-mcp` for ordinary Editor
work; a setup task does not authorize unrelated project writes or publication.
