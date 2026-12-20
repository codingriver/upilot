#!/usr/bin/env python3
"""Validate UPilot skill, registry, config, docs, and repository entry consistency."""

from __future__ import annotations

import argparse
import importlib.util
import json
import re
import sys
import tomllib
from pathlib import Path
from urllib.parse import urlsplit


ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = ROOT.parents[1]

CORE_FILES = [
    "SKILL.md",
    "SKILL.md.template",
    "AGENTS.md.template",
    "template-manifest.json",
    "agents/openai.yaml",
    "agents/openai.yaml.template",
    "references/workflows.md",
    "references/tool-routing.md",
    "references/tool-boundaries.md",
    "references/execution-tools.md",
    "references/diagnostic-modules.md",
    "references/editor-operations.md",
    "references/native-tests-builds.md",
    "references/project-analysis.md",
    "references/safety.md",
    "references/common.md",
    "scripts/install_upilot.py",
    "scripts/check_skill_pack.py",
    "scripts/render_skill_pack.py",
    "scripts/sync_integrations.py",
]

FLOW_REFERENCES = ["references/" + name + ".md" for name in (
    "automation-steps", "builtin-steps", "scoped-tracing", "flow", "flow-step-authoring", "flow-fixture-helpers", "flow-case-authoring", "flow-suite-authoring", "flow-json-authoring",
    "flow-yaml-authoring", "flow-csharp-authoring", "flow-control-flow-authoring",
    "flow-policies-fixtures", "flow-run-control", "flow-ci-reports", "flow-runtime-ui")]
FLOW_ASSETS = ["assets/flow-authoring/" + name for name in (
    "README.md", "ShippingFlowSteps.cs.txt", "ShippingFlowPlanSources.cs.txt",
    "shipping.flow.json", "shipping.flow.yaml", "shipping-invalid.flow.json",
    "shipping-suite.flow.json", "shipping-suite.flow.yaml",
    "shipping-control.flow.json", "shipping-control.flow.yaml",
    "shipping-control-limit.flow.json", "shipping-control-limit.flow.yaml",
    "shipping-policy.flow.json", "shipping-policy.flow.yaml", "shipping-ci.job.json", "runtime-ui-profile.flow.json", "scoped-observations.flow.json")]
BASIC_FILES = ["SKILL.md", "SKILL.md.template", "agents/openai.yaml", "agents/openai.yaml.template", "references/common.md"]
REQUIRED_FILES = {
    "upilot-mcp": CORE_FILES,
    "upilot-flow": BASIC_FILES + FLOW_REFERENCES + FLOW_ASSETS + ["references/builtin-step-index.md", "references/flow-focus-matrix.md"],
    "upilot-diagnostics": BASIC_FILES + ["references/diagnostics.md", "references/performance-capture.md", "references/evidence-retention.md"],
    "upilot-tracer": BASIC_FILES + ["references/monohook-tracing.md", "references/provider-development.md", "references/resource-diagnostics.md"],
    "upilot-assetprobe": BASIC_FILES + ["references/asset-audits.md", "references/migration.md"],
    "upilot-setup": BASIC_FILES + ["references/installation.md", "references/client-configs.md"],
}
REQUIRED_SKILL_REFERENCES = {
    "upilot-mcp": ["references/common.md", "references/tool-routing.md", "references/execution-tools.md", "references/diagnostic-modules.md", "references/editor-operations.md", "references/native-tests-builds.md", "references/project-analysis.md"],
    "upilot-flow": ["references/common.md", *FLOW_REFERENCES],
    "upilot-diagnostics": ["references/common.md", "references/diagnostics.md", "references/performance-capture.md", "references/evidence-retention.md"],
    "upilot-tracer": ["references/common.md", "references/monohook-tracing.md", "references/provider-development.md", "references/resource-diagnostics.md"],
    "upilot-assetprobe": ["references/common.md", "references/asset-audits.md", "references/migration.md"],
    "upilot-setup": ["references/common.md", "references/installation.md", "references/client-configs.md"],
}


def fail(message: str) -> None:
    print(f"ERROR: {message}", file=sys.stderr)
    raise SystemExit(1)


def require_file(relative: str, root: Path | None = None) -> Path:
    path = (root or ROOT) / relative
    if not path.is_file():
        fail(f"missing required file: {relative}")
    return path


def load_renderer():
    path = Path(__file__).with_name("render_skill_pack.py")
    spec = importlib.util.spec_from_file_location("_upilot_skill_renderer", path)
    module = importlib.util.module_from_spec(spec)
    previous = sys.dont_write_bytecode
    try:
        sys.dont_write_bytecode = True
        spec.loader.exec_module(module)
    finally:
        sys.dont_write_bytecode = previous
    return module


def check_generated_source_artifacts() -> dict:
    renderer = load_renderer()
    try:
        manifest, context = renderer.source_context(ROOT)
        expected = renderer.render_skill_outputs(ROOT, context, manifest)
        expected.update(renderer.render_repository_skill_entries(ROOT, context, manifest))
    except (OSError, ValueError) as exc:
        fail(f"Skill template validation failed: {exc}")
    for path, content in expected.items():
        if not path.is_file() or path.read_bytes() != content.encode("utf-8"):
            try:
                relative = path.relative_to(ROOT)
            except ValueError:
                relative = path.relative_to(REPO_ROOT)
            fail(f"generated template artifact is stale: {relative}")
    return manifest


def check_skill_frontmatter(root: Path, name: str) -> None:
    text = require_file("SKILL.md", root).read_text(encoding="utf-8")
    match = re.match(r"^---\n(.*?)\n---\n", text, re.DOTALL)
    if not match:
        fail("SKILL.md is missing YAML frontmatter")
    frontmatter = match.group(1)
    if not re.search(r"^name:\s*" + re.escape(name) + r"\s*$", frontmatter, re.MULTILINE):
        fail("SKILL.md frontmatter has the wrong skill name")
    if "description:" not in frontmatter:
        fail("SKILL.md frontmatter is missing description")
    for reference in REQUIRED_SKILL_REFERENCES.get(name, ["references/common.md"]):
        if reference not in text:
            fail(f"SKILL.md does not mention {reference}")


def check_openai_yaml(root: Path, name: str, installed: bool = False) -> None:
    text = require_file("agents/openai.yaml", root).read_text(encoding="utf-8")
    required_fragments = [
        "display_name:",
        "short_description:",
        "Use $" + name,
        'value: "upilot"',
    ]
    if not installed:
        required_fragments.append('url: "http://127.0.0.1:8011/mcp"')
    for fragment in required_fragments:
        if fragment not in text:
            fail(f"agents/openai.yaml missing fragment: {fragment}")
    if installed:
        match = re.search(r"""^\s*url:\s*["']?([^"'\s]+)["']?\s*$""", text, re.MULTILINE)
        try:
            endpoint = urlsplit(match.group(1) if match else "")
            if (
                endpoint.scheme != "http" or endpoint.hostname not in {"127.0.0.1", "localhost"}
                or endpoint.path != "/mcp" or not endpoint.port
                or endpoint.username or endpoint.password or endpoint.query or endpoint.fragment
            ):
                raise ValueError("expected a loopback HTTP /mcp endpoint with an explicit port")
        except ValueError as exc:
            fail(f"installed agents/openai.yaml endpoint invalid: {exc}")


def check_unity_meta_files(root: Path) -> None:
    for path in [root, *root.rglob("*")]:
        if ".meta" in path.name or "__pycache__" in path.parts:
            continue
        if path.is_file() or path.is_dir():
            meta = path.with_name(path.name + ".meta")
            if not meta.exists():
                fail(f"missing Unity meta file: {meta.relative_to(root.parent)}")


def check_rule_boundaries(roots: list[Path]) -> None:
    """Keep repository development policy out of distributed operating guidance."""
    documents = [ROOT / "AGENTS.md.template"]
    for root in roots:
        documents.extend(root / name for name in ("SKILL.md.template", "SKILL.md"))
        documents.extend(sorted((root / "references").rglob("*.md")))
    forbidden = (
        "Documentation~/", "TODO_UPilot.mcd", "Tests~/UPilotTest",
        "UPilotMcpServerManager", "ServiceLifecycleMachine", "BridgeConnectionController",
    )
    development_headings = re.compile(
        r"^#{1,6}\s+(?:Template-First Maintenance|UPilot Package Acceptance|"
        r"MCP Improvement Feedback|Lifecycle Implementation Acceptance)\s*$",
        re.IGNORECASE | re.MULTILINE,
    )
    for path in documents:
        text = path.read_text(encoding="utf-8")
        normalized = text.replace("\\", "/").casefold()
        for fragment in forbidden:
            if fragment.casefold() in normalized:
                fail(f"repository development rule leaked into {path.relative_to(ROOT.parent).as_posix()}: {fragment}")
        heading = development_headings.search(text)
        if heading:
            fail(f"repository development section leaked into {path.relative_to(ROOT.parent).as_posix()}: {heading[0]}")

    repository_rules = (REPO_ROOT / "AGENTS.md").read_text(encoding="utf-8")
    for fragment in (
        "## Global Lifecycle State Authority", "UPilotMcpServerManager", "ServiceLifecycleMachine",
        "BridgeConnectionController", "## Template-First Maintenance",
        ".agents/skills/upilot-development/SKILL.md",
        ".agents/skills/upilot-development/references/template-maintenance.md",
        ".agents/skills/upilot-development/references/release-workflow.md",
        ".agents/skills/upilot-development/references/release-evidence.md",
        ".agents/skills/upilot-development/references/async-testing.md",
    ):
        if fragment not in repository_rules:
            fail(f"repository development rules missing from root AGENTS.md: {fragment}")
    development = REPO_ROOT / ".agents/skills/upilot-development"
    for relative in (
        "SKILL.md", "references/template-maintenance.md", "references/async-testing.md",
        "references/acceptance.md", "references/flow-execution-cost.md",
        "references/release-workflow.md", "references/release-evidence.md",
        "references/validation-map.md", "references/ci-evidence.md",
    ):
        require_file(relative, development)
    check_local_links(development)

    # Human indexes and historical reports must not become operating prerequisites again.
    documents.extend([REPO_ROOT / "AGENTS.md", development / "SKILL.md"])
    documents.extend(sorted((development / "references").rglob("*.md")))
    migrated_documents = (
        "Documentation~/AgentRules/Development.md", "Documentation~/Release.md",
        "Documentation~/UP001-UP009-Delivery.md",
        "Documentation~/MonoHook-Custom-Point-Tutorial.md",
        "Documentation~/Tracer-Resource-Diagnostics.md",
    )
    for path in documents:
        normalized = path.read_text(encoding="utf-8").replace("\\", "/").casefold()
        for relative in migrated_documents:
            if relative.casefold() in normalized:
                fail(f"active instructions still depend on migrated documentation: {path}: {relative}")


def check_builtin_step_inventories(editor: Path, references: Path) -> None:
    # Static declaration parity only. Runtime support depends on the compiled project.
    declared = set()
    attribute = re.compile(r'^\s*\[\s*FlowStep(?:Attribute)?\(\s*"(upilot\.[^"\s]+)"', re.MULTILINE)
    for path in editor.rglob("*.cs"):
        for step_id in attribute.findall(path.read_text(encoding="utf-8-sig")):
            if step_id in declared:
                fail(f"duplicate production Step declaration: {step_id} ({path})")
            declared.add(step_id)
    if not declared:
        fail("no production Flow Step declarations found")
    for name in ("builtin-step-index.md", "flow-focus-matrix.md"):
        rows = re.findall(r"^\| `(upilot\.[^`]+)` \|", (references / name).read_text(encoding="utf-8"), re.MULTILINE)
        documented = set(rows)
        if documented != declared or len(rows) != len(documented):
            fail(f"{name} differs from production Step declarations: missing={sorted(declared - documented)}, "
                 f"extra={sorted(documented - declared)}, duplicateRows={len(rows) - len(documented)}")


def check_repository_consistency(roots: list[Path]) -> None:
    check_generated_source_artifacts()
    check_rule_boundaries(roots)
    check_builtin_step_inventories(REPO_ROOT / "Editor", ROOT.parent / "upilot-flow/references")
    package_path = REPO_ROOT / "package.json"
    pyproject_path = REPO_ROOT / "upilotserver~" / "pyproject.toml"
    package = package_path.read_text(encoding="utf-8")
    pyproject = pyproject_path.read_text(encoding="utf-8")
    package_data = json.loads(package)
    with pyproject_path.open("rb") as stream:
        pyproject_data = tomllib.load(stream)
    package_version = str(package_data.get("version", ""))
    python_version = str(pyproject_data.get("project", {}).get("version", ""))
    if not re.fullmatch(r"\d+\.\d+\.\d+", package_version):
        fail(f"package.json has an invalid semantic version: {package_version!r}")
    if python_version != package_version:
        fail(
            "package version mismatch: "
            f"package.json={package_version!r}, pyproject.toml={python_version!r}"
        )
    server = (REPO_ROOT / "upilotserver~" / "src" / "upilot_mcp" / "mcp_stdio_server.py").read_text(encoding="utf-8")
    registry = (REPO_ROOT / "upilotserver~" / "src" / "upilot_mcp" / "tool_registry.py").read_text(encoding="utf-8")
    tool_modules = "\n".join(
        path.read_text(encoding="utf-8")
        for path in sorted((REPO_ROOT / "upilotserver~" / "src" / "upilot_mcp" / "mcp_tools").glob("*_tools.py"))
    )
    config = (REPO_ROOT / "upilotserver~" / "src" / "upilot_mcp" / "config.py").read_text(encoding="utf-8")
    agent_setup = (REPO_ROOT / "Editor" / "Core" / "UPilotAgentSetup.cs").read_text(encoding="utf-8")
    task_service = (REPO_ROOT / "upilotserver~" / "src" / "upilot_mcp" / "domain" / "task_service.py").read_text(encoding="utf-8")
    agent_template = (ROOT / "AGENTS.md.template").read_text(encoding="utf-8")
    editor_operations = (ROOT / "references/editor-operations.md").read_text(encoding="utf-8")
    flow_entry = (ROOT.parent / "upilot-flow/SKILL.md").read_text(encoding="utf-8")
    flow_control = (ROOT.parent / "upilot-flow/references/flow-run-control.md").read_text(encoding="utf-8")
    diagnostics = (ROOT.parent / "upilot-diagnostics/references/diagnostics.md").read_text(encoding="utf-8")
    tool_routing = (ROOT / "references/tool-routing.md").read_text(encoding="utf-8")
    repository_rules = (REPO_ROOT / "AGENTS.md").read_text(encoding="utf-8")
    skill = "\n".join(path.read_text(encoding="utf-8") for root in roots
        for path in [root / "SKILL.md", *sorted((root / "references").rglob("*.md"))])
    installation = (ROOT.parent / "upilot-setup/references/installation.md").read_text(encoding="utf-8")
    client_configs = (ROOT.parent / "upilot-setup/references/client-configs.md").read_text(encoding="utf-8")
    installer = (ROOT / "scripts" / "install_upilot.py").read_text(encoding="utf-8")
    sync_engine = (ROOT / "scripts" / "sync_integrations.py").read_text(encoding="utf-8")
    release_builder = (REPO_ROOT / "upilotserver~" / "deploy" / "build_release.py").read_text(encoding="utf-8")
    mcp_example_path = REPO_ROOT / "upilotserver~" / "mcp.example.json"
    mcp_example_text = mcp_example_path.read_text(encoding="utf-8")
    repo_entry = (REPO_ROOT / ".agents" / "skills" / "upilot-mcp" / "SKILL.md").read_text(encoding="utf-8")

    for label, text in {"C# generator": agent_setup, "Python renderer": (ROOT / "scripts/render_skill_pack.py").read_text(encoding="utf-8")}.items():
        if "template-manifest.json" not in text:
            fail(f"{label} does not read the shared template manifest")
    required = {
        "package id": (package, '"name": "io.github.codingriver.upilot"'),
        "HTTP default": (config, "http_port: int = 8011"),
        "stable registry list": (registry, "return sorted(self._items.values(), key=lambda item: item.name)"),
        "server registry source": (server, "REGISTRY.list()"),
        "capability rule": (agent_template, "unity_capabilities_get"),
        "parent rules inheritance": (agent_template, "Parent Agent rules path"),
        "parent rules cycle guard": (agent_template, "skip repeated or circular references"),
        "safe compile procedure": (editor_operations, "unity_safe_compile_and_wait"),
        "no-repeat compile rule": (editor_operations, "Do not compile again when no code changed"),
        "PlayMode deferred compile rule": (editor_operations, "do not call `unity_sync_after_disk_write`"),
        "compile/write timestamp correlation rule": (editor_operations, "lastCompileVerifiedAt"),
        "repository immediate compile boundary snapshots rule": (repository_rules, "`compile_queued`"),
        "repository immediate Domain Reload snapshots rule": (repository_rules, "`domain_reload_starting`"),
        "Skill write batch registration rule": (editor_operations, "unity_write_batch_register(paths, compileWhenEditMode=true)"),
        "Skill PlayMode deferred compile rule": (editor_operations, "resumes its safe-compile workflow"),
        "Skill shared compile owner": (editor_operations, "compileOwnerWriteBatchId"),
        "Skill fixed compile members": (editor_operations, "compileMemberWriteBatchIds"),
        "Skill pre-Refresh boundary": (editor_operations, "fix membership before Refresh"),
        "Skill no historical version acceptance": (editor_operations, "hashes are diagnostic only"),
        "Skill compile/write timestamp correlation rule": (editor_operations, "lastCompileVerifiedAt >= writeBatchCreatedAt"),
        "Skill immediate compiler-finished snapshot rule": (editor_operations, "`compiler_finished`"),
        "Skill immediate Domain Reload recovery snapshot rule": (editor_operations, "`domain_reload_recovered/verifying`"),
        "Agent compile procedure routing": (agent_template, "editor-operations.md"),
        "Agent bounded execution routing": (agent_template, "execution-tools.md"),
        "Agent Flow control routing": (agent_template, "flow-run-control.md"),
        "Flow status entry": (flow_entry, "unity_flow_status"),
        "Flow reset entry": (flow_entry, "unity_flow_reset"),
        "Flow status procedure": (flow_control, "unity_flow_status"),
        "Flow reset procedure": (flow_control, "unity_flow_reset"),
        "Flow status diagnostic routing": (diagnostics, "unity_flow_status"),
        "Flow status tool routing": (tool_routing, "unity_flow_status"),
        "Flow reset tool routing": (tool_routing, "unity_flow_reset"),
        "HTTP-only Agent rule": (agent_template, "Third-party AI tools must connect through Streamable HTTP"),
        "internal WebSocket rule": (agent_template, "WebSocket transport is internal to MCP Server <-> Unity Bridge"),
        "HTTP-only Skill rule": (skill, "only third-party AI client transport"),
        "UPilot Tracer Skill discovery": ((ROOT.parent / "upilot-tracer/SKILL.md").read_text(encoding="utf-8"), "name: upilot-tracer"),
        "UPilot Tracer terminology": (skill, "`追踪器`, and `the tracer` mean UPilot Tracer (`UPilot 追踪器`)"),
        "explicit remote UPM ref documentation": (installation, "--upm-ref <STABLE_RELEASE_TAG>"),
        "local UPM documentation": (installation, "--use-local-upm"),
        "HTTP installer config": (installer, "url = {toml_string(f'http://127.0.0.1:{args.http_port}/mcp')}"),
        "Claude Skill install": (sync_engine, '".claude'),
        "shared Codex Cursor OpenCode Skill install": (sync_engine, '".agents'),
        "Unity-owned online sync": (task_service, '"agent.integrations.sync"'),
        "shared Skill root documentation": (installation, ".agents/skills"),
        "Claude Skill root documentation": (installation, ".claude/skills"),
        "OpenCode MCP documentation": (client_configs, "OpenCode project MCP config belongs in `opencode.json`"),
        "explicit remote ref error": (installer, "Remote UPM installation requires --upm-ref"),
        "repository skill entry": (repo_entry, "../../../skills/upilot-mcp/SKILL.md"),
        "focused test selectors": (skill, "testNames"),
        "bounded task ending": (skill, "Duplicates are normal ending/not_found responses"),
        "bounded scene summary": (skill, "unity_scene_summary"),
        "guarded prefab patch": (skill, "unity_prefab_patch"),
        "no external compilers": (agent_template, "Never use external compilers"),
        "no shell batchmode": (agent_template, "Never invoke Unity batchmode"),
        "no shell compile errors": (agent_template, "Never substitute shell-based"),
    }
    for label, (text, fragment) in required.items():
        if " ".join(fragment.split()) not in " ".join(text.split()):
            fail(f"repository consistency check failed for {label}: missing {fragment}")

    for tool in (
        "unity_capabilities_get",
        "unity_tools_find",
        "unity_operation_list",
        "unity_operation_get",
        "unity_task_start",
        "unity_task_status",
        "unity_task_cancel",
        "unity_flow_status",
        "unity_flow_reset",
        "unity_monohook_tracing_status",
        "unity_monohook_tracing_configure",
        "unity_monohook_tracing_events",
        "unity_prefab_patch",
        "unity_scene_summary",
    ):
        if f"def {tool}" not in tool_modules:
            fail(f"core tool is not registered: {tool}")

    if "UIFlow" in ROOT.joinpath("SKILL.md").read_text(encoding="utf-8"):
        fail("canonical core SKILL.md must not preload legacy UIFlow guidance")

    forbidden_installer_fragments = {
        "hardcoded default UPM ref": "DEFAULT_UPM_REF",
        "generated stdio client transport": '"--transport", "stdio"',
        "generated internal Bridge port": '"--port", "8765"',
    }
    for label, fragment in forbidden_installer_fragments.items():
        if fragment in installer:
            fail(f"installer still contains {label}: {fragment}")

    for label, fragment in {
        "release stdio type": '"type": "stdio"',
        "release command config": '"command": cmd',
        "release args config": '"args": args',
    }.items():
        if fragment in release_builder:
            fail(f"release builder still emits {label}: {fragment}")

    try:
        mcp_example = json.loads(mcp_example_text)
        example_server = mcp_example["mcpServers"]["upilot"]
    except (KeyError, TypeError, ValueError) as exc:
        fail(f"invalid HTTP MCP example config: {exc}")
    if example_server.get("url") != "http://127.0.0.1:8011/mcp":
        fail("mcp.example.json must use the default HTTP /mcp endpoint")
    if any(key in example_server for key in ("command", "args", "env", "transport")):
        fail("mcp.example.json must not configure a client-side process or stdio transport")

    if re.search(r"\bv\d+\.\d+\.\d+\b", installation):
        fail("installation documentation must not hardcode a semantic release tag")


def check_installed_integrity() -> None:
    metadata_path = ROOT / ".upilot-install.json"
    if not metadata_path.is_file():
        fail("installed Skill is unmanaged/unverified: .upilot-install.json is missing")
    try:
        metadata = json.loads(metadata_path.read_text(encoding="utf-8"))
        if not isinstance(metadata, dict):
            raise ValueError("expected a JSON object")
        schema_version = metadata.get("schemaVersion")
        version = metadata.get("templateVersion")
        recorded = metadata.get("contentSha256")
        if type(schema_version) is not int or schema_version != 2:
            raise ValueError("schemaVersion must be 2")
        if type(version) is not int or version <= 0:
            raise ValueError("templateVersion must be a positive integer")
        if metadata.get("skillName") != ROOT.name:
            raise ValueError("skillName must identify this installed Skill directory")
        if not isinstance(recorded, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", recorded):
            raise ValueError("contentSha256 must be a SHA256 hex string")
        template_hash = metadata.get("templateSha256")
        context = metadata.get("renderContext")
        if not isinstance(template_hash, str) or not re.fullmatch(r"[0-9a-fA-F]{64}", template_hash):
            raise ValueError("templateSha256 must be a SHA256 hex string")
        if not isinstance(context, dict) or not all(
            isinstance(context.get(key), str) and bool(context[key])
            for key in ("projectPath", "mcpUrl", "healthUrl", "upilotPackageVersion")
        ):
            raise ValueError("renderContext is incomplete")
        if not isinstance(metadata.get("renderedAt"), str) or not metadata["renderedAt"]:
            raise ValueError("renderedAt is required")
    except (OSError, ValueError) as exc:
        fail(f"installed Skill metadata invalid: {exc}")

    # Import the helper beside this checker, never code from an untrusted --root.
    path = Path(__file__).with_name("install_upilot.py")
    spec = importlib.util.spec_from_file_location("_upilot_skill_installer", path)
    module = importlib.util.module_from_spec(spec)
    previous = sys.dont_write_bytecode
    try:
        sys.dont_write_bytecode = True
        spec.loader.exec_module(module)
        actual = module._skill_content_hash(ROOT)
    finally:
        sys.dont_write_bytecode = previous
    if recorded.lower() != actual:
        fail(f"installed Skill content hash mismatch: recorded={recorded} actual={actual}; checker did not modify files")
    renderer = load_renderer()
    pack_root = ROOT.parent / "upilot-mcp"
    manifest = renderer.load_manifest(pack_root)
    if version != manifest["skillPackVersion"] or template_hash != renderer.template_sha256(pack_root, manifest):
        fail("installed Skill template hash/version mismatch")
    render_context = renderer.build_context(
        manifest, http_port=urlsplit(context["mcpUrl"]).port, project_path=context["projectPath"],
        package=context["upilotPackageVersion"])
    if render_context["mcpUrl"] != context["mcpUrl"] or render_context["healthUrl"] != context["healthUrl"]:
        fail("installed endpoint context mismatch")
    for path, expected in renderer.render_skill_outputs(pack_root, render_context, manifest).items():
        if ROOT not in path.parents:
            continue
        if path.read_bytes() != expected.encode("utf-8"):
            fail(f"installed generated artifact differs from its template: {path}")


def check_local_links(root: Path) -> None:
    documents = [root / "SKILL.md", *sorted((root / "references").rglob("*.md"))]
    for document in documents:
        text = document.read_text(encoding="utf-8")
        text = re.sub(r"(?ms)^```.*?^```[^\n]*", "", text)
        for target in re.findall(r"\]\(([^)\s]+)\)", text):
            if "://" in target or target.startswith(("#", "<")):
                continue
            relative = target.split("#", 1)[0]
            if relative and not (document.parent / relative).exists():
                fail(f"missing local reference in {document}: {target}")


def main(argv: list[str] | None = None) -> int:
    global ROOT, REPO_ROOT
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mode", choices=("auto", "source", "installed"), default="auto")
    parser.add_argument("--root", type=Path, default=Path(__file__).resolve().parents[1])
    args = parser.parse_args(argv)
    ROOT = args.root.expanduser().resolve()
    REPO_ROOT = ROOT.parent.parent
    is_source = ROOT == REPO_ROOT / "skills" / "upilot-mcp" and all(
        (REPO_ROOT / relative).is_file()
        for relative in ("package.json", "upilotserver~/pyproject.toml", "Editor/Core/UPilotAgentSetup.cs")
    )
    mode = args.mode
    if mode == "auto":
        if (ROOT / ".upilot-install.json").exists():
            mode = "installed"
        elif is_source:
            mode = "source"
        else:
            fail("cannot identify Skill layout; use --mode installed for an installation or --mode source for repository source")
    if mode == "source" and not is_source:
        fail("source mode requires the repository skills/upilot-mcp directory")
    print(f"Checking UPilot Skill: mode={mode} root={ROOT}")
    if mode == "source":
        manifest = check_generated_source_artifacts()
        names = tuple(entry["name"] for entry in manifest["skills"])
        missing = REQUIRED_FILES.keys() - set(names)
        if missing:
            fail(f"missing required specialist Skills: {sorted(missing)}")
        roots = [load_renderer().skill_root(ROOT, entry) for entry in manifest["skills"]]
    else:
        # Use the manifest beside the trusted checker, not metadata from --root.
        trusted = load_renderer().load_manifest(Path(__file__).resolve().parents[1])
        if ROOT.name not in {entry["name"] for entry in trusted["skills"]}:
            fail("installed mode requires a manifest-declared Skill directory")
        roots = [ROOT]
    for root in roots:
        for relative in REQUIRED_FILES.get(root.name, BASIC_FILES):
            require_file(relative, root)
        check_skill_frontmatter(root, root.name)
        check_openai_yaml(root, root.name, installed=mode == "installed")
        check_local_links(root)
        if mode == "source":
            check_unity_meta_files(root)
    if mode == "source":
        check_repository_consistency(roots)
    else:
        check_installed_integrity()
    print(f"UPilot skill pack ok (mode={mode})")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
