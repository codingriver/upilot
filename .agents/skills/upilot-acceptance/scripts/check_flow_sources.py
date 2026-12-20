"""Read-only syntax and file reference checks for UPilot's shared Flow sources."""
import json
from pathlib import Path

import yaml


PACKAGE = Path(__file__).resolve().parents[4] / "Tests~/UPilot.Tests"
FLOW = PACKAGE / "Tests/Flow"
PREFIX = "Packages/io.github.codingriver.upilot.tests/"
UI_SUITES = {
    "IMGUI/IMGUI-Editor.flow.json",
    "UGUI/UGUI.flow.json",
    "UIToolkit/UIToolkit-Runtime.flow.json",
    "UIToolkit/UIToolkit-Editor.flow.json",
}


def unique_mapping(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate key {key!r}")
        result[key] = value
    return result


class FlowLoader(yaml.BaseLoader):
    # Preserve mapping keys as strings, including YAML 1.1 words such as 'on'.
    def construct_mapping(self, node, deep=False):
        for key, _ in node.value:
            if not isinstance(key, yaml.ScalarNode) or (key.value == "<<" and not key.style):
                raise ValueError(f"invalid YAML mapping key at line {key.start_mark.line + 1}")
        return unique_mapping(self.construct_pairs(node, deep=deep))

    def compose_node(self, parent, index):
        event = self.peek_event()
        if event.anchor or event.tag:
            raise ValueError(f"unsupported YAML anchor, alias or tag at line {event.start_mark.line + 1}")
        return super().compose_node(parent, index)


def invalid_number(token):
    raise ValueError(f"invalid JSON number {token}")


def read_source(path):
    text = path.read_text(encoding="utf-8-sig")
    if path.suffix == ".json":
        return json.loads(text, object_pairs_hook=unique_mapping, parse_constant=invalid_number)
    return yaml.load(text, Loader=FlowLoader)


def step_groups(node):
    if isinstance(node, list):
        for child in node:
            yield from step_groups(child)
    elif isinstance(node, dict):
        if node.get("kind") == "StepGroup":
            yield node.get("path")
        for child in node.values():
            yield from step_groups(child)


def references(path, document):
    for group in step_groups(document):
        if not isinstance(group, str) or not group.endswith((".stepgroup.json", ".stepgroup.yaml")):
            raise ValueError(f"invalid StepGroup path {group!r}")
        if group.startswith(PREFIX):
            yield PACKAGE / group.removeprefix(PREFIX)
    if path.name.endswith(".flow.yaml") and isinstance(document, dict):
        data = document.get("data")
        if isinstance(data, dict):
            for field in ("from_csv", "from_json"):
                if field in data:
                    yield path.parent / data[field]


def main():
    pending = {p for p in FLOW.rglob("*") if p.is_file() and p.suffix in (".json", ".yaml")}
    if not any(p.name.endswith((".flow.json", ".flow.yaml")) for p in pending):
        raise SystemExit(f"No Flow sources under {FLOW}")
    checked = set()
    errors = []
    suites = FLOW / "Suites"
    ui_sources = {
        path.relative_to(suites).as_posix()
        for family in ("UGUI", "UIToolkit", "IMGUI")
        for path in (suites / family).rglob("*")
        if path.name.endswith((".flow.json", ".flow.yaml"))
    }
    for missing in sorted(UI_SUITES - ui_sources):
        errors.append(f"Missing UI suite: {missing}")
    for extra in sorted(ui_sources - UI_SUITES):
        errors.append(f"Unexpected UI suite: {extra}")
    while pending:
        path = pending.pop()
        checked.add(path)
        try:
            document = read_source(path)
            for target in references(path, document):
                target = target.resolve()
                if not target.is_relative_to(PACKAGE) or not target.is_file():
                    errors.append(f"{path}: missing or outside test package: {target}")
                elif target.suffix in (".json", ".yaml") and target not in checked:
                    pending.add(target)
        except (OSError, ValueError, TypeError, RecursionError, yaml.YAMLError) as error:
            errors.append(f"{path}: {error}")
    if errors:
        raise SystemExit("\n".join(sorted(errors)))
    print(f"Checked {len(checked)} JSON/YAML files and their shared StepGroup and data references.")


if __name__ == "__main__":
    main()
