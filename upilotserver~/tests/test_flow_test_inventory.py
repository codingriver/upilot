import importlib.util
import json
from pathlib import Path

import pytest

spec = importlib.util.spec_from_file_location(
    "flow_test_inventory", Path(__file__).resolve().parents[1] / "scripts/flow_test_inventory.py")
inventory = importlib.util.module_from_spec(spec)
spec.loader.exec_module(inventory)


def write(root, relative, value):
    path = root / relative
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(value if isinstance(value, str) else json.dumps(value), encoding="utf-8")
    return path


def test_closest_assembly_and_guid_reference_preserve_optional_boundary(tmp_path):
    base = "Tests~/UPilot.Tests/"
    write(tmp_path, base + "Tests/Editor/Base.asmdef", {"name": "Base", "includePlatforms": ["Editor"]})
    write(tmp_path, base + "Tests/Editor/Optional/Optional.asmdef", {
        "name": "Optional", "defineConstraints": ["OPTIONAL"], "noEngineReferences": True})
    write(tmp_path, base + "Tests/Editor/Optional/Optional.asmdef.meta", "guid: optional-guid\n")
    write(tmp_path, base + "Tests/Editor/Optional/Fixture.cs", "namespace Example { class OptionalTests {} }")
    write(tmp_path, base + "External/Optional.asmref", {"reference": "GUID:optional-guid"})
    write(tmp_path, base + "External/Fixture.cs", "namespace Example { class ReferencedTests {} }")
    write(tmp_path, base + "Tests/Editor/Fixture.cs", "namespace Example { class BaseTests {} }")
    result = inventory.inventory(tmp_path)
    assert result["sourceCount"] == 3
    assert result["assemblyCount"] == 2
    assert [item["assembly"] for item in result["sources"]].count("Optional") == 2
    assert all(item["constraints"] == ["OPTIONAL"] for item in result["sources"] if item["assembly"] == "Optional")
