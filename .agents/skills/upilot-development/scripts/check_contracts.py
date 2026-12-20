"""Read-only checks for repository instructions. Run separately from the distributed pack validator."""
import json
import re
from pathlib import Path
from urllib.parse import unquote

ROOT = Path(__file__).resolve().parents[4]
INTERNAL = ROOT / ".agents/skills"
INDEX = INTERNAL / "upilot-development/references/contract-index.md"
MANIFEST = ROOT / "skills/upilot-mcp/template-manifest.json"
RULE_DIRS = (
    ".", ".github", "Editor", "Editor/Core", "Editor/Lifecycle", "Editor/Flow",
    "Editor/Execution", "Editor/Optional", "Editor/AssetProbe", "Tests~/UPilot.Tests",
    "skills", "upilotserver~",
)


def read(path):
    return path.read_text(encoding="utf-8-sig")


def headings(path):
    for title in re.findall(r"^#{1,6}\s+(.+)$", read(path), re.MULTILINE):
        yield re.sub(r"[^\w -]", "", title.strip().lower()).replace(" ", "-")


def links(path):
    """Check inline repository links, ignoring sample links inside fenced code."""
    fenced = False
    for line_no, line in enumerate(read(path).splitlines(), 1):
        if line.lstrip().startswith(("```", "~~~")):
            fenced = not fenced
            continue
        if fenced:
            continue
        for raw in re.findall(r"\]\(([^)]+)\)", line):
            if re.match(r"[a-zA-Z]+:|//", raw):
                continue
            location, _, anchor = unquote(raw).partition("#")
            target = (path.parent / location).resolve() if location else path
            where = f"{path.relative_to(ROOT)}:{line_no}"
            if not target.is_relative_to(ROOT) or not target.exists():
                yield f"{where} missing or outside repository: {raw}"
            elif target.relative_to(ROOT).parts[:1] in {("Plans~",), ("Documentation~",)}:
                yield f"{where} retired dependency: {raw}"
            elif anchor and target.is_file() and target.suffix in {".md", ".mcd"}:
                if anchor.lower() not in headings(target):
                    yield f"{where} unknown heading: {raw}"


def main():
    names = {entry["name"] for entry in json.loads(read(MANIFEST))["skills"]}
    internal = {p.parent.name for p in INTERNAL.glob("upilot-*/SKILL.md")} - names
    routing = read(ROOT / "AGENTS.md") + read(INDEX)
    errors = []
    docs = {ROOT / p / "AGENTS.md" for p in RULE_DIRS}
    docs.update(ROOT / f for f in ("README.md", "TODO_UPilot.mcd", "upilotserver~/deploy/MACOS.md"))
    for name in sorted(internal):
        directory = INTERNAL / name
        if f"/{name}/SKILL.md" not in routing:
            errors.append(f"Missing route to {name}")
        if not (directory / "agents/openai.yaml").is_file():
            errors.append(f"Missing interface for {name}")
        docs.update(directory.rglob("*.md"))
    for path in sorted(docs):
        if not path.is_file():
            errors.append(f"Missing document: {path.relative_to(ROOT)}")
            continue
        errors.extend(links(path))
    for path in sorted((ROOT / "skills").rglob("*.md*")):
        if path.name.endswith((".md", ".md.template")) and path.name != "AGENTS.md":
            body = read(path).replace("\\", "/")
            if any(f"/{name}/" in body for name in internal) or "Plans~/" in body:
                errors.append(f"Internal reference in distributed content: {path.relative_to(ROOT)}")
    if errors:
        raise SystemExit("\n".join(errors))
    print(f"Verified {len(docs)} documents, {len(internal)} internal Skills, {len(names)} distributed Skills")


if __name__ == "__main__":
    main()
