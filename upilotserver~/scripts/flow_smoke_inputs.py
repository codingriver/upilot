"""Smoke-only source fixtures and report assertions; never executes Flow callbacks."""
import base64
from contextlib import contextmanager
import hashlib
import json
from pathlib import Path
import tempfile

from upilot_mcp import flow_ci

ROOT = Path(__file__).resolve().parents[2]
FIXTURE_MARKER = "__PREPARE_FIXTURES__"


def expected_identity(items):
    if len(items) != 1:
        raise ValueError("Native YAML sources retain independent complete plans.")
    return {key: items[0][key] for key in ("caseIds", "selection")}


def repository_path(relative):
    path = (ROOT / relative).resolve()
    path.relative_to(ROOT)
    return path


@contextmanager
def staged_sources(items, project):
    """Own a unique temporary fixture directory, removed before business execution.

    StepGroups accept project-relative paths. Their maintained source stays in the
    shared test package; public import freezes the generated files once. No Unity
    asset import or business callbacks occur in this source preparation helper.
    """
    workspace = (project / "Assets/UPilotTestWorkspace").resolve()
    workspace.relative_to(project.resolve())
    workspace.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="FlowPrepareSmoke-", dir=workspace) as directory:
        staging = Path(directory).resolve()
        staging.relative_to(workspace)  # Verify recursive cleanup target before writing.
        sources = []
        for index, item in enumerate(items):
            source = repository_path(item["path"])
            raw = source.read_bytes()
            if item.get("fixtures"):
                target = staging / str(index)
                target.mkdir()
                relative = target.relative_to(project).as_posix()
                for fixture in sorted(repository_path(item["fixtures"]).iterdir()):
                    if not fixture.name.endswith((".stepgroup.json", ".stepgroup.yaml")):
                        continue
                    (target / fixture.name).write_text(
                        fixture.read_text(encoding="utf-8-sig").replace(FIXTURE_MARKER, relative),
                        encoding="utf-8", newline="\n")
                raw = raw.replace(FIXTURE_MARKER.encode(), relative.encode())
            if FIXTURE_MARKER.encode() in raw:
                raise ValueError("Unprepared StepGroup source fixture.")
            sources.append({"sourcePath": str(source), "rawBase64": base64.b64encode(raw).decode("ascii"),
                            "expectedSha256": hashlib.sha256(raw).hexdigest()})
        yield sources


def verify_prepare_reports(items, evidence, project):
    """Use declared Case reports; a missing Reload selection receipt fails the smoke."""
    exported = evidence["exported"]
    summary = json.loads(Path(exported["summary"]["path"]).read_text(encoding="utf-8-sig"))
    children = flow_ci.verify_child_summaries(summary, exported, project)
    checked = []
    for item in items:
        for case_id, expected in item.get("prepareReports", {}).items():
            rows = [row for row in summary["caseRuns"] if row["caseId"] == case_id]
            if len(rows) != 1 or rows[0].get("runId") not in children:
                raise ValueError("Missing unique Prepare smoke report: " + case_id)
            actual = children[rows[0]["runId"]].get("prepare")
            if actual != expected:
                raise ValueError(f"Prepare report mismatch for {case_id}: expected={expected!r}, actual={actual!r}")
            checked.append(case_id)
    return checked
