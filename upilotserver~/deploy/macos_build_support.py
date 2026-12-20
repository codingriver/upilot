"""Source metadata and resources for the standalone macOS candidate."""

from __future__ import annotations

import ast
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import tomllib

SERVER_ROOT = Path(__file__).resolve().parents[1]
REPO_ROOT = SERVER_ROOT.parent
UPILOT_UPDATE_PROTOCOL_VERSION = 1


def coordinated_update_protocol_version(repo_root: Path | None = None) -> int | None:
    """Advertise only the contract declared by both sources included in this release.

    No Server import/runtime or Unity invocation is allowed during manifest generation.
    Missing declarations mean an older source tree and omit this optional capability.
    """
    root = repo_root or REPO_ROOT
    editor = root / "Editor/Core/UPilotMcpUpdateService.cs"
    server = root / "upilotserver~/src/upilot_mcp/mcp_tools/status_tools.py"
    if not editor.is_file() or not server.is_file():
        return None
    editor_version = re.search(r"\bconst\s+int\s+ProtocolVersion\s*=\s*([0-9]+)\s*;",
                               editor.read_text(encoding="utf-8-sig"))
    tree = ast.parse(server.read_text(encoding="utf-8-sig"), filename=str(server))
    declarations = [node.value for node in tree.body if isinstance(node, ast.Assign)
                    and any(isinstance(target, ast.Name) and target.id == "UPILOT_UPDATE_PROTOCOL_VERSION"
                            for target in node.targets)]
    functions = {node.name for node in tree.body if isinstance(node, ast.AsyncFunctionDef)}
    if editor_version is None or not declarations or not {
            "unity_upilot_update", "unity_upilot_update_status"}.issubset(functions):
        return None
    if len(declarations) != 1 or not isinstance(declarations[0], ast.Constant):
        raise ValueError("Invalid Server UPilot update protocol declaration")
    server_version = declarations[0].value
    # Protocol 2 requires source distribution and a published dependency lock.
    if type(server_version) is int and server_version == 2 and int(editor_version.group(1)) == 2:
        return None
    if (type(server_version) is not int or server_version != UPILOT_UPDATE_PROTOCOL_VERSION
            or int(editor_version.group(1)) != UPILOT_UPDATE_PROTOCOL_VERSION):
        raise ValueError("Editor and Server UPilot update protocol declarations differ or are unsupported")
    return UPILOT_UPDATE_PROTOCOL_VERSION


def version_output(version: str, channel: str, commit: str, protocol: str = "1") -> str:
    return f"upilot-mcp {version} channel={channel} commit={commit or 'unknown'} protocol={protocol}"


def read_pyproject_version() -> str:
    data = tomllib.loads((SERVER_ROOT / "pyproject.toml").read_text(encoding="utf-8"))
    version = data.get("project", {}).get("version")
    if not isinstance(version, str) or not version:
        raise ValueError("Missing Python project version")
    return version


def read_upm_version() -> str:
    data = json.loads((REPO_ROOT / "package.json").read_text(encoding="utf-8"))
    version = data.get("version")
    if not isinstance(version, str) or not version:
        raise ValueError("Missing UPM package version")
    return version


def sha256(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        for chunk in iter(lambda: f.read(1024 * 1024), b""):
            h.update(chunk)
    return h.hexdigest()


def collect_skill_resources(skill_root: Path) -> list[Path]:
    """Bundle only manifest-declared Skills, preserving their sibling directories."""
    script = skill_root / "scripts/render_skill_pack.py"
    spec = importlib.util.spec_from_file_location("upilot_bundle_skill_renderer", script)
    if spec is None or spec.loader is None:
        raise ValueError("UPilot Skill renderer could not be loaded")
    renderer = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(renderer)
    manifest, context = renderer.source_context(skill_root)
    resources = []
    for entry in manifest["skills"]:
        directory = renderer.skill_root(skill_root, entry)
        # The renderer owns the managed-file filter and checks source containment.
        files = renderer.render_skill_files(skill_root, context, manifest, entry)
        for relative in files:
            path = directory / relative
            if not path.is_file():
                raise FileNotFoundError("Missing generated UPilot Skill resource: " + str(path))
            resources.append(path)
    return sorted(resources, key=lambda path: path.relative_to(skill_root.parent).as_posix().lower())


def skill_data_arguments(skill_root: Path, resources: list[Path]) -> list[str]:
    arguments = []
    for resource in resources:
        destination = "skills/" + resource.parent.relative_to(skill_root.parent).as_posix()
        arguments.extend(["--add-data", f"{resource}{os.pathsep}{destination}"])
    return arguments
