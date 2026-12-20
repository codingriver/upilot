"""Export the built-in index or focus policy from a saved catalog, without dispatching work."""
import argparse
import json
from pathlib import Path
import re
import sys


INDEX = "builtin-step-index.md"
FOCUS = "flow-focus-matrix.md"


def production_steps(payload):
    if "result" in payload:  # Official exact-project evidence client envelope.
        if payload.get("tool") != "unity_automation_tests_catalog" or not payload["result"].get("ok"):
            raise ValueError("Expected a successful Step catalog observation")
        payload = payload["result"]
    if "ok" in payload and payload["ok"] is not True:
        raise ValueError("Expected a successful Step catalog")
    data = payload.get("data", payload)
    steps = sorted(
        (step for step in data["steps"]
         if step["stepId"].startswith("upilot.")
         and not step["stepId"].startswith(("upilot.test.", "upilot.acceptance."))),
        key=lambda step: step["stepId"],
    )
    for previous, current in zip(steps, steps[1:]):
        if previous["stepId"] == current["stepId"]:
            raise ValueError("Duplicate Step in catalog: " + current["stepId"])
    return steps


def policy_line(key):
    path, replay, notes = key
    return f"- `{path}`: replay policy `{replay}`. {notes}".rstrip()


def focus_data(step):
    focus = step.get("metadata", {}).get("focus") or {}
    if not focus.get("inputPath"):
        raise ValueError("Missing focus declaration: " + step["stepId"])
    values = [focus[key] for key in ("osForeground", "unityView", "control", "inputPath")]
    row = "| `" + step["stepId"] + "` | " + " | ".join(values) + " | " + str(focus["recoveryLimit"]) + " |"
    return row, (focus["inputPath"], focus["replayPolicy"], focus.get("notes", ""))


def render(payload, retained=None):
    steps = production_steps(payload)
    lines = [
        "# Built-in Flow focus requirements", "",
        "Generated from the compiled catalog's `metadata.focus` by",
        "`scripts/export_focus_matrix.py`. The package's `FlowFocusPolicies` is the",
        "authoritative built-in policy; regenerate after changing a driver or Step.",
        "Project/custom and test-only Steps are excluded. Missing metadata means unknown,",
        "never focus-independent. This inventory is a declaration, not execution evidence.", "",
        "`required`: verify before and during the dependent action. `notRequired`: do not",
        "acquire as blanket setup. `arguments`: use the parameter contract below.",
        "`callee`: the selected business method/menu/test must declare its requirements.",
        "No row establishes physical desktop keyboard, IME or system-shortcut coverage.", "",
        "| Step | OS foreground | Unity view | Control | Input path | Recovery limit |",
        "| --- | --- | --- | --- | --- | --- |",
    ]
    rows = {}
    policies = set()
    for step in steps:
        rows[step["stepId"]], key = focus_data(step)
        policies.add(key)
    for step_id, (_, focus_row) in (retained or {}).items():
        rows[step_id] = focus_row
    lines.extend(rows[key] for key in sorted(rows))
    lines += ["", "## Driver and replay contracts", ""]
    lines.extend(policy_line(key) for key in sorted(policies))
    lines += ["", f"Declared production built-ins: {len(rows)}.", ""]
    return "\n".join(lines)


def family(step):
    key = step["stepId"].removeprefix("upilot.")
    if key.startswith(("tracer_", "method_profiler_")):
        return "追踪与方法计时"
    if key.startswith("runtime_ui_"):
        return "PlayMode 运行时 UI"
    if ".IMGUI." in step["typeIdentity"]:
        return "IMGUI 输入与观察"
    if ".Menu." in step["typeIdentity"]:
        return "菜单"
    if key.startswith("flow."):
        return "Editor UI Toolkit 与窗口证据"
    if key.startswith(("asset_", "file_", "material_", "shader_", "prefab_")):
        return "资源、文件与 Prefab"
    if key.startswith(("scene_", "open_scene", "selection_", "object_", "component_")):
        return "场景、选择、对象与组件"
    if key.startswith(("editor_", "ensure_focus", "enter_", "pause_", "resume_")):
        return "Editor 操作与模式"
    return "断言、工作区、证据与通用动作"


def index_row(step):
    title = " ".join(step["subtitle"].split()).replace("|", "\\|")
    return f"| `{step['stepId']}` | {title} |"


def render_index(payload, retained=None):
    groups = {}
    for step in production_steps(payload):
        groups.setdefault(family(step), {})[step["stepId"]] = index_row(step)
    for step_id, (index, _) in (retained or {}).items():
        groups.setdefault("菜单", {})[step_id] = index
    lines = ["# 内置 Flow Step 索引", "", "由编译目录生成；这不是当前项目的准入或执行证明。",
             "见[选型指南](builtin-steps.md)。字段、输出、平台和项目扩展以目标项目实时目录为准。", ""]
    for group, steps in sorted(groups.items()):
        lines += ["## " + group, "", "| Step ID | 用途 |", "| --- | --- |"]
        lines.extend(steps[key] for key in sorted(steps))
        lines.append("")
    return "\n".join(lines)


def declarations(editor):
    # Keep the same declaration boundary as check_skill_pack.check_builtin_step_inventories.
    attribute = re.compile(r'^\s*\[\s*FlowStep(?:Attribute)?\(\s*"(upilot\.[^"\s]+)"', re.MULTILINE)
    declared = {}
    for path in editor.rglob("*.cs"):
        for key in attribute.findall(path.read_text(encoding="utf-8-sig")):
            if key in declared:
                raise ValueError(f"Duplicate production Step: {key} in {path}")
            declared[key] = path
    if not declared:
        raise ValueError(f"No production Step declarations under {editor}")
    return declared


def baseline_rows(path, declared):
    lines = path.read_text(encoding="utf-8-sig").splitlines()
    rows, heading = {}, ""
    for line in lines:
        if line.startswith("## "):
            heading = line
        match = re.match(r"^\| `(upilot\.[^`]+)` \|", line)
        if match:
            key = match[1]
            if key in rows:
                raise ValueError(f"Duplicate baseline row: {key} in {path}")
            rows[key] = (heading, line)
    extra = rows.keys() - declared.keys()
    if extra:
        raise ValueError(f"Unknown production IDs in {path}: {sorted(extra)}")
    return rows, lines


def retained_menus(directory, declared, missing, policies):
    index, _ = baseline_rows(directory / INDEX, declared)
    focus, focus_lines = baseline_rows(directory / FOCUS, declared)
    if index.keys() != focus.keys() or missing - index.keys():
        raise ValueError(f"Incomplete baseline: differences={sorted(index.keys() ^ focus.keys())}, "
                         f"uncovered={sorted(missing - index.keys())}")
    retained = {}
    for key in sorted(missing):
        # Retain literal published rows only. Never construct a synthetic compiled Step.
        heading, row = index[key]
        _, focus_row = focus[key]
        cells = focus_row.split(" | ")
        if (heading != "## 菜单" or not row.endswith(" |") or not row.partition(" | ")[-1][:-2].strip()
                or len(cells) != 6
                or not re.fullmatch(r"\d+ \|", cells[-1]) or not all(cells[1:-1])):
            raise ValueError("Invalid menu baseline row: " + key)
        path = cells[-2]
        matching = {policy_line(policy) for policy in policies if policy[0] == path}
        original = {line for line in focus_lines if line.startswith(f"- `{path}`: replay policy ")}
        if not matching or matching != original:
            raise ValueError("Missing or conflicting menu replay policy: " + key)
        retained[key] = row, focus_row
    return retained


def full_inventory(catalogs, editor, baseline):
    declared = declarations(editor)
    compiled, origins, signatures = {}, {}, {}
    policies = set()
    for path, payload in catalogs:
        for step in production_steps(payload):
            key = step["stepId"]
            # Assembly versions and implementation revisions may vary between builds.
            identity = tuple(part.strip() for part in step["typeIdentity"].split(",")[:2])
            row, policy = focus_data(step)
            signature = identity, family(step), index_row(step), row, policy
            if key in signatures and signatures[key] != signature:
                raise ValueError(f"Conflicting Step: {key} in {origins[key]} and {path}")
            signatures[key], compiled[key], origins[key] = signature, step, path
            policies.add(policy)
    extra = compiled.keys() - declared.keys()
    missing = declared.keys() - compiled.keys()
    if extra or any(not baseline or declared[key].parent != editor / "Flow/MenuSteps" for key in missing):
        raise ValueError(f"Catalog coverage mismatch: missing={sorted(missing)}, extra={sorted(extra)}")
    retained = retained_menus(baseline, declared, missing, policies) if baseline else {}
    print(f"Compiled {len(compiled)} of {len(declared)} declared built-ins.", file=sys.stderr)
    if retained:
        print(f"Uncompiled menu rows retained from {baseline}: {', '.join(retained)}", file=sys.stderr)
    return {"steps": list(compiled.values())}, retained


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--catalog", type=Path, required=True, action="append",
                        help="Saved unity_automation_tests_catalog or CatalogJson response. Repeat with --editor.")
    parser.add_argument("--editor", type=Path, help="Production Editor directory. Require full Step coverage.")
    parser.add_argument("--baseline", type=Path,
                        help="Snapshot directory containing both published tables. Retain only uncompiled menu rows.")
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--check", action="store_true")
    parser.add_argument("--kind", choices=("focus", "index"), default="focus")
    args = parser.parse_args(argv)
    references = Path(__file__).resolve().parents[1] / "references"
    if args.output.resolve() in (references / INDEX, references / FOCUS):
        if args.output.resolve() != references / (INDEX if args.kind == "index" else FOCUS):
            parser.error("--kind does not match the published output")
        source = references.parents[2] / "Editor"
        if not source.is_dir() or args.editor and args.editor.resolve() != source:
            parser.error("Published references require the package's own Editor declarations")
        args.editor = source
    if not args.editor and (args.baseline or len(args.catalog) > 1):
        parser.error("Combining catalogs or using a baseline requires --editor")
    try:
        catalogs = ((path, json.loads(path.read_text(encoding="utf-8-sig"))) for path in args.catalog)
        if args.editor:
            payload, retained = full_inventory(catalogs, args.editor, args.baseline)
        else:
            payload, retained = next(catalogs)[1], {}
        text = (render_index if args.kind == "index" else render)(payload, retained)
    except (OSError, KeyError, TypeError, ValueError, AttributeError) as exc:
        parser.error(str(exc))
    if args.check:
        if args.output.read_text(encoding="utf-8") != text:
            raise SystemExit("Output differs from the compiled catalog")
    else:
        args.output.write_text(text, encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()
