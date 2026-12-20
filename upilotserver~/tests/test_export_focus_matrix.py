"""Regression checks for the offline, cross-Unity built-in Step inventory."""
import importlib.util
import json
from pathlib import Path

import pytest


SCRIPT = Path(__file__).resolve().parents[2] / "skills/upilot-flow/scripts/export_focus_matrix.py"
spec = importlib.util.spec_from_file_location("export_focus_matrix", SCRIPT)
export = importlib.util.module_from_spec(spec)
spec.loader.exec_module(export)


def step(name, title="Preserved | title", path="shared", menu=False):
    return {
        "stepId": "upilot." + name,
        "typeIdentity": "Example.Step, UPilot.Flow." + ("Menu." if menu else "") + "Editor",
        "subtitle": title,
        "metadata": {"focus": dict(osForeground="notRequired", unityView="notRequired", control="notRequired",
                                   inputPath=path, recoveryLimit=0, replayPolicy="none", notes="Documented.")},
    }


def receipt(path, *steps):
    payload = {"tool": "unity_automation_tests_catalog",
               "result": {"ok": True, "data": {"steps": steps}}}
    path.write_text(json.dumps(payload), encoding="utf-8-sig")
    return ["--catalog", str(path)]


@pytest.fixture
def editor(tmp_path):
    source = tmp_path / "Editor"
    (source / "Flow/MenuSteps").mkdir(parents=True)
    (source / "Actions.cs").write_text('[FlowStep("upilot.common")]\n[FlowStepAttribute("upilot.input")]')
    (source / "Flow/MenuSteps/Menu.cs").write_text('[FlowStep("upilot.menu", Subtitle = "Preserved | title")]')
    return ["--editor", str(source)]


@pytest.fixture
def baseline(tmp_path):
    directory = tmp_path / "snapshot"
    directory.mkdir()
    data = {"steps": [step("common"), step("input", path="retired"), step("menu", menu=True)]}
    (directory / export.INDEX).write_text(export.render_index(data), encoding="utf-8")
    (directory / export.FOCUS).write_text(export.render(data), encoding="utf-8")
    return ["--baseline", str(directory)]


@pytest.mark.parametrize("kind", ["focus", "index"])
def test_union_uses_compiled_rows_and_only_carries_missing_menu_rows(tmp_path, editor, baseline, kind, capsys):
    output = tmp_path / "test.md"
    args = ["--output", str(output), "--kind", kind]
    a = receipt(tmp_path / "a", step("common"), step("test.mock"), step("acceptance.fixture"))
    b = receipt(tmp_path / "b", dict(step("common"), implementationRevision="other"),
                step("input", "New title", "current"))
    export.main(args + a)  # Historical single-project view.
    assert output.read_text(encoding="utf-8").count("| `upilot.") == 1
    export.main(args + a + b + editor + baseline)
    message = capsys.readouterr().err
    assert "Compiled 2 of 3" in message and "upilot.menu" in message and "snapshot" in message
    combined = output.read_text(encoding="utf-8")
    assert combined.count("| `upilot.") == 3
    if kind == "focus":
        assert "Declared production built-ins: 3." in combined
        assert "`current`: replay" in combined and "retired" not in combined
    else:
        assert "New title" in combined and "Preserved \\| title" in combined
    export.main(args + b + a + editor + baseline + ["--check"])
    c = receipt(tmp_path / "c", step("menu", menu=True))
    export.main(args + c + b + a + editor + ["--check"])
    # A real 6.4 row takes precedence over the historical one.
    c = receipt(tmp_path / "c", step("menu", "Updated", "native", menu=True))
    with pytest.raises(SystemExit, match="differs"):
        export.main(args + a + b + c + editor + baseline + ["--check"])
    assert output.read_text(encoding="utf-8") == combined
    export.main(args + a + b + c + editor + baseline)
    assert ("Updated" if kind == "index" else "native") in output.read_text(encoding="utf-8")


@pytest.mark.parametrize("field", ["title", "notes", "type", "duplicate", "extra", "missing", "no_baseline",
                                   "no_editor", "duplicate_declaration", "missing_policy", "failed_catalog"])
def test_rejects_ambiguous_or_incomplete_catalogs_before_writing(field, editor, baseline, tmp_path):
    output = tmp_path / "untouched.md"
    output.write_text("original")
    second = step("common")
    if field == "title":
        second["subtitle"] = "Conflicting"
    if field == "notes":
        second["metadata"]["focus"]["notes"] = "Different contract"
    if field == "type":
        second["typeIdentity"] = "Different.Type, UPilot.Flow.Editor"
    if field == "missing_policy":
        second["metadata"].clear()
    if field == "duplicate_declaration":
        (Path(editor[1]) / "Other.cs").write_text('[FlowStep("upilot.input")]')
    a = receipt(tmp_path / "a", step("common"))
    if field == "failed_catalog":
        (tmp_path / "a").write_text('{"ok":false,"data":{"steps":[]}}')
    others = [second] + ([] if field == "missing" else [step("input")])
    if field == "duplicate":
        others.append(step("input"))
    if field == "extra":
        others.append(step("extra"))
    b = receipt(tmp_path / "b", *others)
    args = a + b + (editor if field != "no_editor" else []) + (baseline if field != "no_baseline" else [])
    with pytest.raises(SystemExit):
        export.main(args + ["--output", str(output)])
    assert output.read_text() == "original"


@pytest.mark.parametrize("file,old,new", [
    (export.INDEX, "upilot.input", "upilot.replaced"),
    (export.FOCUS, "upilot.menu", "upilot.common"),
    (export.FOCUS, "Documented.", "Changed."),
    (export.INDEX, "## 菜单", "## Other"),
])
def test_baseline_pair_must_match_source_and_driver(file, old, new, tmp_path, editor, baseline):
    path = Path(baseline[1]) / file
    path.write_text(path.read_text(encoding="utf-8").replace(old, new), encoding="utf-8")
    args = receipt(tmp_path / "a", step("common"), step("input"))
    with pytest.raises(SystemExit):
        export.main(args + editor + baseline + ["--output", str(tmp_path / "out.md")])
    assert not (tmp_path / "out.md").exists()


def test_default_single_catalog_cannot_shrink_shipped_tables(tmp_path, monkeypatch, editor):
    package = tmp_path / "skills/upilot-flow"
    monkeypatch.setattr(export, "__file__", str(package / "scripts/export_focus_matrix.py"))
    output = package / "references" / export.FOCUS
    output.parent.mkdir(parents=True)
    output.write_text("original")
    args = receipt(tmp_path / "a", step("common"), step("input"))
    with pytest.raises(SystemExit):
        export.main(args + ["--output", str(output)])
    assert output.read_text() == "original"


def test_new_production_step_needs_a_real_catalog_row(tmp_path, editor, baseline):
    (Path(editor[1]) / "New.cs").write_text('[FlowStep("upilot.new")]')
    output = tmp_path / "new.md"
    args = receipt(tmp_path / "a", step("common"), step("input")) + editor + baseline + ["--output", str(output)]
    with pytest.raises(SystemExit):
        export.main(args)
    export.main(args + receipt(tmp_path / "b", step("new")))
    assert output.read_text(encoding="utf-8").count("| `upilot.") == 4
