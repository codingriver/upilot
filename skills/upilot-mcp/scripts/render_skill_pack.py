#!/usr/bin/env python3
"""Render and verify the tracked UPilot Skill entrypoint artifacts."""

from __future__ import annotations

import argparse
from datetime import datetime, timezone
import hashlib
import json
from pathlib import Path, PurePosixPath
import stat
import re
import sys


ROOT = Path(__file__).resolve().parents[1]
MANIFEST_NAME = "template-manifest.json"
ALLOWED_TOKENS = {
    "rulesVersion",
    "skillPackVersion",
    "upilotPackageVersion",
    "projectPath",
    "parentAgentRulesPath",
    "mcpUrl",
    "healthUrl",
    "generatedAt",
}
TOKEN_PATTERN = re.compile(r"\{\{\s*([A-Za-z][A-Za-z0-9]*)\s*\}\}")


class TemplateError(ValueError):
    pass


def _unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise TemplateError(f"duplicate manifest property: {key}")
        result[key] = value
    return result


def _relative_path(value: str, label: str) -> Path:
    if not isinstance(value, str) or not value or "\\" in value or ":" in value:
        raise TemplateError(f"{label} must be a safe relative path")
    path = PurePosixPath(value)
    if path.is_absolute() or any(part in ("", ".", "..") for part in value.split("/")):
        raise TemplateError(f"{label} must be a contained relative path")
    return Path(*path.parts)


def _safe_path(base: Path, path: Path, *, file: bool = False) -> Path:
    base, path = Path(base).absolute(), Path(path).absolute()
    if path != base and base not in path.parents:
        raise TemplateError(f"source path escapes package skills: {path}")
    for part in (path, *path.parents):
        try:
            info = part.lstat()
        except FileNotFoundError:
            continue
        if stat.S_ISLNK(info.st_mode) or getattr(info, "st_file_attributes", 0) & 0x400:
            raise TemplateError(f"source path contains a symbolic link or junction: {part}")
    if file and not path.is_file():
        raise TemplateError(f"source file is missing: {path}")
    return path


def skill_root(root: Path, entry: dict) -> Path:
    directory = entry.get("directory")
    if not isinstance(directory, str) or not re.fullmatch(r"[a-z0-9]+(?:-[a-z0-9]+)*", directory):
        raise TemplateError("skill directory must be one lowercase name")
    return _safe_path(root.parent, root.parent / directory)


def source_skill_entry(root: Path, manifest: dict, name: str) -> dict:
    try:
        return next(entry for entry in manifest["skills"] if entry["name"] == name)
    except StopIteration as exc:
        raise TemplateError(f"unknown Skill: {name}") from exc


def load_manifest(root: Path = ROOT) -> dict:
    root = Path(root).absolute()
    path = _safe_path(root, root / MANIFEST_NAME, file=True)
    try:
        manifest = json.loads(path.read_text(encoding="utf-8"), object_pairs_hook=_unique_object)
    except (OSError, json.JSONDecodeError) as exc:
        raise TemplateError(f"invalid template manifest {path}: {exc}") from exc
    if not isinstance(manifest, dict) or type(manifest.get("schemaVersion")) is not int or manifest["schemaVersion"] != 2:
        raise TemplateError("template manifest schemaVersion must be 2")
    if set(manifest) != {"schemaVersion", "agentRulesVersion", "skillPackVersion", "defaultHttpPort", "templates", "skills", "legacySkillNames"}:
        raise TemplateError("template manifest contains missing or unknown fields")
    for key in ("agentRulesVersion", "skillPackVersion"):
        value = manifest.get(key)
        if type(value) is not int or value <= 0:
            raise TemplateError(f"template manifest {key} must be a positive integer")
    port = manifest.get("defaultHttpPort")
    if type(port) is not int or not 1 <= port <= 65535:
        raise TemplateError("template manifest defaultHttpPort must be in 1..65535")
    templates = manifest.get("templates")
    if not isinstance(templates, dict) or set(templates) != {"agentRules", "skill", "openai"}:
        raise TemplateError("template manifest templates must define agentRules, skill, and openai")
    if templates["skill"] != "SKILL.md.template" or templates["openai"] != "agents/openai.yaml.template":
        raise TemplateError("Skill entrypoint templates must use their fixed filenames")
    paths = []
    for key, relative in templates.items():
        paths.append(_safe_path(root, root / _relative_path(relative, f"template {key}"), file=True))
    if len(set(paths)) != len(paths):
        raise TemplateError("template paths must be unique")
    entries = manifest["skills"]
    if not isinstance(entries, list) or not entries:
        raise TemplateError("template manifest skills must be a nonempty array")
    names, destinations, shared_sources = set(), set(), []
    for entry in entries:
        if not isinstance(entry, dict) or set(entry) != {"name", "directory", "sharedFiles"}:
            raise TemplateError("each Skill must define name, directory, and sharedFiles")
        name = entry["name"]
        if not isinstance(name, str) or name != entry["directory"] or not re.fullmatch(r"[a-z0-9]+(?:-[a-z0-9]+)*", name):
            raise TemplateError("Skill name and directory must be matching lowercase names")
        if name in names:
            raise TemplateError(f"duplicate Skill: {name}")
        names.add(name)
        directory = skill_root(root, entry)
        for relative in ("SKILL.md.template", "agents/openai.yaml.template"):
            _safe_path(directory, directory / relative, file=True)
        shared = entry["sharedFiles"]
        if not isinstance(shared, list):
            raise TemplateError(f"{name}.sharedFiles must be an array")
        targets = set()
        for item in shared:
            if not isinstance(item, dict) or set(item) != {"source", "target"}:
                raise TemplateError("sharedFiles items must define source and target")
            source_relative = _relative_path(item["source"], "shared source")
            target_relative = _relative_path(item["target"], "shared target")
            if len(source_relative.parts) < 2 or target_relative.parts[0] not in ("references", "assets"):
                raise TemplateError("shared files must target references or assets")
            if target_relative.as_posix().casefold() in targets:
                raise TemplateError(f"duplicate shared target in {name}: {item['target']}")
            targets.add(target_relative.as_posix().casefold())
            source = _safe_path(root.parent, root.parent / source_relative, file=True)
            target = _safe_path(directory, directory / target_relative)
            if source == target:
                raise TemplateError("a shared file cannot copy itself")
            destinations.add(str(target).casefold())
            shared_sources.append((source_relative.parts[0], source))
    if root.name not in names or entries[0]["directory"] != root.name:
        raise TemplateError("the core Skill must be the first manifest Skill")
    for owner, source in shared_sources:
        if owner not in names or str(source).casefold() in destinations:
            raise TemplateError("shared source must be an authoritative file in a declared Skill, not a generated copy")
    legacy = manifest["legacySkillNames"]
    if not isinstance(legacy, list) or not all(isinstance(name, str) for name in legacy) or len(set(legacy)) != len(legacy):
        raise TemplateError("legacySkillNames must be a unique array")
    for name in legacy:
        if not isinstance(name, str) or not re.fullmatch(r"[a-z0-9]+(?:-[a-z0-9]+)*", name) or name in names:
            raise TemplateError("legacy Skill names must be distinct safe names")
    return manifest


def package_version(root: Path = ROOT) -> str:
    path = root.parents[1] / "package.json"
    try:
        value = json.loads(path.read_text(encoding="utf-8")).get("version")
    except (OSError, json.JSONDecodeError):
        value = None
    return str(value or "unknown")


def build_context(
    manifest: dict,
    *,
    http_port: int | None = None,
    project_path: str = "(runtime-selected Unity project)",
    package: str = "unknown",
    parent_agent_rules_path: str = "(none)",
    generated_at: str | None = None,
) -> dict[str, str]:
    port = manifest["defaultHttpPort"] if http_port is None else http_port
    if type(port) is not int or port < 1 or port > 65535:
        raise TemplateError("http port must be in 1..65535")
    if any("\n" in value or "\r" in value for value in (project_path, package, parent_agent_rules_path)):
        raise TemplateError("template context values must not contain newlines")
    return {
        "rulesVersion": str(manifest["agentRulesVersion"]),
        "skillPackVersion": str(manifest["skillPackVersion"]),
        "upilotPackageVersion": package,
        "projectPath": project_path,
        "parentAgentRulesPath": parent_agent_rules_path,
        "mcpUrl": f"http://127.0.0.1:{port}/mcp",
        "healthUrl": f"http://127.0.0.1:{port}/health",
        "generatedAt": generated_at or datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
    }


def render_text(template: str, context: dict[str, str], *, label: str) -> str:
    unknown = sorted(set(TOKEN_PATTERN.findall(template)) - ALLOWED_TOKENS)
    if unknown:
        raise TemplateError(f"{label} contains unknown template tokens: {', '.join(unknown)}")
    missing = sorted(token for token in set(TOKEN_PATTERN.findall(template)) if token not in context)
    if missing:
        raise TemplateError(f"{label} is missing template values: {', '.join(missing)}")
    rendered = TOKEN_PATTERN.sub(lambda match: context[match.group(1)], template)
    if "{{" in rendered or "}}" in rendered:
        raise TemplateError(f"{label} contains an unresolved or malformed template token")
    return rendered.replace("\r\n", "\n").replace("\r", "\n").rstrip() + "\n"


def render_template(root: Path, manifest: dict, key: str, context: dict[str, str]) -> str:
    relative = manifest["templates"][key]
    text = (root / relative).read_text(encoding="utf-8")
    if key != "agentRules" and "generatedAt" in TOKEN_PATTERN.findall(text):
        raise TemplateError(f"{relative} must not use generatedAt; Skill outputs must be deterministic")
    return render_text(text, context, label=relative)


def _managed_file(relative: Path) -> bool:
    return relative.name.lower() != ".upilot-install.json" and not any(
        part.lower() == "__pycache__" or part.lower().endswith((".meta", ".pyc", ".pyo"))
        for part in relative.parts)


def _render_skill_templates(root: Path, context: dict[str, str], entry: dict) -> dict[Path, str]:
    directory = skill_root(root, entry)
    outputs = {}
    for source, target in (("SKILL.md.template", "SKILL.md"), ("agents/openai.yaml.template", "agents/openai.yaml")):
        path = _safe_path(directory, directory / source, file=True)
        text = path.read_text(encoding="utf-8")
        if "generatedAt" in TOKEN_PATTERN.findall(text):
            raise TemplateError(f"{path} must not use generatedAt; Skill outputs must be deterministic")
        outputs[directory / target] = render_text(text, context, label=str(path))
    return outputs


def render_skill_files(root: Path, context: dict[str, str], manifest: dict, entry: dict) -> dict[str, bytes]:
    directory = skill_root(root, entry)
    files = {}
    for path in directory.rglob("*"):
        _safe_path(directory, path)
        if path.is_file() and _managed_file(path.relative_to(directory)):
            files[path.relative_to(directory).as_posix()] = path.read_bytes()
    for path, content in _render_skill_templates(root, context, entry).items():
        files[path.relative_to(directory).as_posix()] = content.encode("utf-8")
    for item in entry["sharedFiles"]:
        source = _safe_path(root.parent, root.parent / _relative_path(item["source"], "shared source"), file=True)
        files[item["target"]] = source.read_bytes()
    return files


def render_skill_outputs(root: Path, context: dict[str, str], manifest: dict | None = None) -> dict[Path, str]:
    manifest = manifest or load_manifest(root)
    outputs = {}
    for entry in manifest["skills"]:
        directory = skill_root(root, entry)
        outputs.update(_render_skill_templates(root, context, entry))
        for item in entry["sharedFiles"]:
            source = _safe_path(root.parent, root.parent / _relative_path(item["source"], "shared source"), file=True)
            outputs[directory / item["target"]] = source.read_bytes().decode("utf-8")
    return outputs


def render_repository_skill_entries(root: Path, context: dict[str, str], manifest: dict) -> dict[Path, str]:
    """Keep repository discovery metadata derived from the authoritative Skill templates."""
    repository = root.parents[1]
    if root != repository / "skills" / "upilot-mcp" or not (repository / "Editor/Core/UPilotAgentSetup.cs").is_file():
        return {}
    outputs = {}
    for entry in manifest["skills"]:
        directory = skill_root(root, entry)
        skill = _render_skill_templates(root, context, entry)[directory / "SKILL.md"]
        frontmatter = re.match(r"\A---\n.*?\n---\n", skill, re.DOTALL)
        if not frontmatter:
            raise TemplateError(f"Skill frontmatter is missing: {directory}")
        name = entry["name"]
        target = _safe_path(repository, repository / ".agents/skills" / name / "SKILL.md")
        outputs[target] = (
            frontmatter.group(0)
            + f"\n<!-- Generated from skills/{name}/SKILL.md.template. Do not edit directly. -->\n\n"
            + f"# {name}\n\nThis is the repository discovery pointer. Read the authoritative Skill at\n"
            + f"`../../../skills/{name}/SKILL.md` and follow its relevant references.\n"
        )
    return outputs


def template_sha256(root: Path, manifest: dict | None = None) -> str:
    manifest = manifest or load_manifest(root)
    digest = hashlib.sha256()
    paths = [root / MANIFEST_NAME, root / manifest["templates"]["agentRules"]]
    for entry in manifest["skills"]:
        directory = skill_root(root, entry)
        paths.extend(directory / relative for relative in ("SKILL.md.template", "agents/openai.yaml.template"))
    for path in sorted(paths, key=lambda path: path.relative_to(root.parent).as_posix()):
        relative = path.relative_to(root.parent).as_posix()
        digest.update(relative.encode("utf-8") + b"\0" + path.read_bytes() + b"\0")
    return digest.hexdigest()


def source_context(root: Path = ROOT, *, http_port: int | None = None, project_path: str = "", package: str = "") -> tuple[dict, dict[str, str]]:
    manifest = load_manifest(root)
    context = build_context(
        manifest,
        http_port=http_port,
        project_path=project_path or "(runtime-selected Unity project)",
        package=package or package_version(root),
    )
    return manifest, context


def main(argv: list[str] | None = None) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    action = parser.add_mutually_exclusive_group()
    action.add_argument("--check", action="store_true", help="Verify tracked generated files (default)")
    action.add_argument("--write", action="store_true", help="Rewrite tracked generated files")
    parser.add_argument("--root", type=Path, default=ROOT)
    parser.add_argument("--http-port", type=int)
    parser.add_argument("--project-path", default="")
    parser.add_argument("--package-version", default="")
    args = parser.parse_args(argv)
    root = args.root.expanduser().absolute()
    try:
        manifest, context = source_context(
            root,
            http_port=args.http_port,
            project_path=args.project_path,
            package=args.package_version,
        )
        outputs = render_skill_outputs(root, context, manifest)
        if root == ROOT:
            outputs.update(render_repository_skill_entries(root, context, manifest))
        drift: list[str] = []
        for path, expected in outputs.items():
            actual = path.read_bytes() if path.is_file() else None
            if actual == expected.encode("utf-8"):
                continue
            if args.write:
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(expected, encoding="utf-8", newline="\n")
                print(f"Rendered {path}")
            else:
                drift.append(str(path))
        if drift:
            raise TemplateError("generated Skill artifacts are stale: " + ", ".join(drift))
        print(f"UPilot Skill templates ok: root={root} skillPackVersion={manifest['skillPackVersion']}")
        return 0
    except (OSError, TemplateError) as exc:
        print(f"ERROR: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
