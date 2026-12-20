"""Submit one FlowPlan through the official MCP Operation contract and observe its original run."""
from __future__ import annotations

import argparse
from contextlib import contextmanager
import asyncio
import hashlib
import json
import math
import os
import re
from pathlib import Path, PurePosixPath
import time
import traceback
from urllib.parse import quote, urlsplit
import sys
from zipfile import ZIP_DEFLATED, ZipFile

from mcp import ClientSession
from mcp.client.streamable_http import streamable_http_client

from .client_probe import _payload
from .flow_artifacts import console_range, RECORD_FIELDS, read_record, exported_value, published_record_path
from .flow_plan import authored_selection, valid_selection_tier


class _ClientTiming:
    """One observation segment, independent of Unity deadlines and previous resumes."""
    def __init__(self):
        self.started = time.perf_counter()
        self.samples = {}

    @contextmanager
    def measure(self, name):
        started = time.perf_counter()
        try:
            yield
        finally:
            elapsed = (time.perf_counter() - started) * 1000
            item = self.samples.setdefault(name, {"count": 0, "totalMs": 0.0, "maxMs": 0.0})
            item["count"] += 1
            item["totalMs"] += elapsed
            item["maxMs"] = max(item["maxMs"], elapsed)

    def snapshot(self):
        return {"version": 1, "scope": "client-session-observation-segment",
                "totalMs": (time.perf_counter() - self.started) * 1000,
                "semantics": "RPC includes transport/server/Unity response wait; never add to Unity runtime. Final evidence write excluded.",
                "samples": {key: dict(value) for key, value in self.samples.items()}}


class CiError(RuntimeError):
    pass


class _ReceiptWriteError(CiError):
    """A second save must never truncate a pending receipt."""


def _publish_receipt(output: Path, evidence: dict, *, first_write: bool, resume: dict | None) -> None:
    pending, published = output / "ci-result.tmp", output / "ci-result.json"
    try:
        # Exclusive creation protects an interrupted publish, including a Start reply
        # that has not yet made it into the last successfully published snapshot.
        content = json.dumps(evidence, ensure_ascii=False, indent=2, allow_nan=False)
        with pending.open("x", encoding="utf-8") as stream:
            if first_write and published.exists():
                # Python integrations can continue in place only from this exact snapshot.
                if resume is None or not same_identity(json.loads(published.read_bytes()), resume):
                    stream.close()
                    pending.unlink()
                    raise _ReceiptWriteError("CI_OUTPUT_ALREADY_USED: choose a fresh output directory.")
            stream.write(content)
    except (OSError, ValueError, TypeError) as exc:
        raise _ReceiptWriteError(f"CI_RECEIPT_WRITE_FAILED: {pending}") from exc
    try:
        os.replace(pending, published)
    except OSError as exc:
        raise _ReceiptWriteError(f"CI_RECEIPT_PUBLISH_FAILED: complete snapshot retained at {pending}") from exc


def _validate_resume(receipt: dict, job: dict, project: str, expected_identity: dict | None) -> None:
    # A missing or malformed receipt must never turn a resume into a submission.
    if (not isinstance(receipt, dict) or receipt.get("version") != 1
            or receipt.get("sendState") != "response_received" or receipt.get("project") != project
            or not same_identity(receipt.get("job"), job)
            or not same_identity(receipt.get("expectedIdentity"), expected_identity)
            or type(receipt.get("observationDeadlineUtcMs")) is not int):
        raise CiError("RESUME_ORIGINAL_IDENTITY_REQUIRED")
    op = receipt.get("operationId")
    start = receipt.get("start") or {}
    original = start.get("data") or (start.get("error") or {}).get("detail") or {}
    validated = _data(receipt.get("validation") or {}).get("normalizedJobSpec") or {}
    if (not isinstance(op, str) or not op.strip() or original.get("operationId") != op
            or not validated.get("expectedPlanHash") or not same_identity(validated.get("flowPlan"), job.get("flowPlan"))):
        raise CiError("RESUME_ORIGINAL_IDENTITY_REQUIRED")
    state = receipt.get("state") or {}
    if state and state.get("operationId") != op:
        raise CiError("OPERATION_IDENTITY_MISMATCH")
    for item in (original, state, state.get("lastStatusData") or {}):
        if item.get("runId") and item["runId"] != receipt.get("originalRunId"):
            raise CiError("RUN_IDENTITY_MISMATCH")
    if expected_identity is not None and not same_identity(plan_identity(job.get("flowPlan", {})), expected_identity):
        raise CiError("RESUME_SELECTION_CHANGED")


def _data(response: dict) -> dict:
    if response.get("ok") is not True or not isinstance(response.get("data"), dict):
        error = response.get("error") or {}
        raise CiError(str(error.get("code") or "MCP_RESULT_INVALID") + ": " + str(error.get("message") or "Missing result"))
    return response["data"]


def _outcome(value) -> str:
    value = str(value or "").replace("_", "").lower()
    return {"cancelled": "canceled", "timeout": "timedout"}.get(value, value)


_PASSED = {"succeeded", "succeededwithwarnings"}
_FAILED = {"failed", "canceled", "timedout"}
_VERIFIED = {"Verified", "NotRequired"}


def _operation_summary_status_matches(operation_status, summary_status) -> bool:
    operation_status, summary_status = _outcome(operation_status), _outcome(summary_status)
    # Official Step/Suite terminalStatusMapping accepts both success statuses;
    # TaskDomainService commits either as Operation Succeeded. Preserve raw
    # summary/Case statuses, especially expected-failure SucceededWithWarnings.
    return operation_status == summary_status or (
        operation_status == "succeeded" and summary_status == "succeededwithwarnings")


def _dimensions_verified(value: dict) -> bool:
    return (value.get("cleanupOutcome") in _VERIFIED and value.get("evidenceOutcome") in _VERIFIED
            and value.get("reportOutcome") == "Written" and not value.get("unresolvedResources"))


def _summary_dimension_values_match(state: dict, summary: dict) -> bool:
    # Compare dimensions actually emitted at this report scope; contradictory
    # facts cannot be ignored. The authoritative Operation dimensions are required.
    return all(key not in summary or summary[key] == state.get(key) for key in (
        "businessOutcome", "cleanupOutcome", "evidenceOutcome", "reportOutcome"))


def _summary_dimensions_match(state: dict, summary: dict) -> bool:
    return not summary.get("unresolvedResources") and _summary_dimension_values_match(state, summary)


def _rows_result(summary: dict) -> int:
    rows = summary.get("cases")
    if not isinstance(rows, list) or not rows or any(not isinstance(row, dict)
            or row.get("stage") != "Completed" or row.get("cleanupState") not in _VERIFIED for row in rows):
        return 2
    outcomes = {_outcome(row.get("outcome")) for row in rows}
    if not outcomes <= _PASSED | _FAILED | {"skipped"}:
        return 2
    if outcomes & _FAILED:
        return 1
    if (outcomes == {"skipped"} and _outcome(summary.get("outcome")) == "canceled"
            and _outcome(summary.get("businessOutcome")) == "canceled"):
        return 1
    return 0 if outcomes & _PASSED else 2


def _expected_child_verified(case: dict, child: dict) -> bool:
    if not isinstance(child, dict):
        return False
    rows = child.get("cases")
    if not isinstance(rows, list) or any(not isinstance(row, dict)
            or row.get("stage") != "Completed"
            or _outcome(row.get("outcome")) not in _PASSED | _FAILED | {"skipped"} for row in rows):
        return False
    if case.get("status") == "SucceededWithWarnings":
        # Retained reports from the original expected-business-failure contract.
        return _rows_result(child) != 2 and not child.get("unresolvedResources")
    cleanup = child.get("cleanup")
    return (case.get("status") == "Succeeded" and isinstance(cleanup, dict)
            and cleanup.get("frameworkReleaseOutcome") == "Verified"
            and cleanup.get("unresolvedResources") == [] and not child.get("unresolvedResources")
            and child.get("reportOutcome") == "Written"
            and case.get("reportOutcome") == "Written" and bool(case.get("faults")))


def _expected_errors_match(case: dict, child: dict, definition: dict) -> bool:
    if not _expected_child_verified(case, child):
        return False
    expected = definition.get("expectedErrorCodes")
    if not isinstance(expected, list) or not expected or any(not isinstance(code, str) or not code for code in expected):
        return False
    original = _outcome(case.get("originalStatus"))
    if (original not in {"failed", "timedout"} or _outcome(child.get("outcome")) != original
            or not case.get("errorCode") or child.get("failureSignature") != case["errorCode"]):
        return False
    codes = [case["errorCode"]]
    for fault in case.get("faults") or []:
        if not isinstance(fault, dict) or fault.get("blocksExecutor") or not fault.get("code"):
            return False
        codes.append(fault["code"])
    for row in child["cases"]:
        code = row.get("errorCode")
        if _outcome(row.get("outcome")) in {"failed", "timedout"} and not code:
            return False
        if code:
            codes.append(code)
    return all(code in expected for code in codes)


def classify_result(state: dict, summary: dict | None = None, child_summaries: dict | None = None,
                    authored_plan: dict | None = None, expected_plan_hash: str | None = None) -> int:
    """Unknown evidence never becomes a passing build."""
    if state.get("terminal") is not True or state.get("artifactErrors") or state.get("artifactPersistenceError"):
        return 2
    if state.get("cleanupSucceeded") is not True or state.get("cleanupPending") is True:
        return 2
    if not _dimensions_verified(state):
        return 2
    if not isinstance(summary, dict):
        return 2
    if summary.get("version") != 2 or not summary.get("operationId") or not (summary.get("suiteRunId") or summary.get("runId")):
        return 2
    # Current parent reports bind the original authored plan and compiled hash.
    # Use the originally validated authored input, tied to its compiled plan hash.
    if (not isinstance(authored_plan, dict) or not expected_plan_hash
            or summary.get("planHash") != expected_plan_hash):
        return 2
    try:
        identity = plan_identity(authored_plan)
    except (CiError, ValueError, TypeError):
        return 2
    rows = summary.get("caseRuns")
    if (not isinstance(rows, list) or any(not isinstance(row, dict) for row in rows)
            or [(row.get("caseId"), row.get("rowId")) for row in rows]
            != [(row["caseId"], row["selectionId"]) for row in identity["selection"]]):
        return 2
    if not _summary_dimensions_match(state, summary):
        return 2
    status = _outcome(state.get("status"))
    summary_status = summary.get("status") if "caseRuns" in summary else summary.get("outcome")
    if summary_status is not None and not _operation_summary_status_matches(status, summary_status):
        return 2
    business = _outcome(state.get("businessOutcome"))
    if business not in _PASSED | _FAILED:
        return 2
    case_runs = summary.get("caseRuns")
    if isinstance(case_runs, list):
        if not case_runs:
            return 2
        expected_failures = 0
        failed = False
        for case in case_runs:
            if not isinstance(case, dict):
                return 2
            case_status = _outcome(case.get("status"))
            if case.get("status") in {"Succeeded", "SucceededWithWarnings"} and (
                    case.get("startIntent") is not True or case.get("startCommitted") is not True
                    or not case.get("runId")):
                return 2
            if case.get("startIntent") is True and case.get("startCommitted") is not True:
                return 2
            if case.get("startCommitted") is True and (case.get("expectedFailureMatched") is not True and case.get("cleanupOutcome") not in {"Verified", "NotRequired"}
                    or case.get("reportOutcome") != "Written" or not case.get("summarySha256")):
                return 2
            if case.get("startCommitted") is True and case.get("expectedFailureMatched") is not True and "evidenceOutcome" in case and case["evidenceOutcome"] not in _VERIFIED:
                return 2
            if case.get("startCommitted") is True and "businessOutcome" in case and _outcome(case["businessOutcome"]) not in _PASSED | _FAILED:
                return 2
            if case.get("expectedFailureMatched") is True:
                child = (child_summaries or {}).get(case.get("runId"))
                definitions = [item for item in authored_plan["caseDefinitions"] if item.get("caseId") == case.get("caseId")]
                if len(definitions) != 1:
                    return 2
                if case_status not in _PASSED or not _expected_errors_match(case, child, definitions[0]):
                    return 2
                expected_failures += 1
            elif _outcome(case.get("businessOutcome")) in _FAILED and case_status in _PASSED:
                return 2
            if case_status not in _PASSED:
                if case_status not in _FAILED | {"notrun"}:
                    return 2
                failed = True
        if failed:
            return 1 if status in _FAILED else 2
        if business in _FAILED and not (business == "failed" and expected_failures):
            return 2
    else:
        rows_result = _rows_result(summary)
        if rows_result == 2:
            return 2
        if rows_result == 1 or business in _FAILED:
            return 1 if status in _FAILED else 2
    if status in _PASSED:
        return 0
    if status in _FAILED:
        return 1 if business in _FAILED else 2
    return 2


def verify_child_summaries(summary: dict, exported: dict, project: Path) -> dict:
    """Resolve each committed Case only through its explicit exported declaration."""
    children = {}
    for case in summary.get("caseRuns", []):
        if not isinstance(case, dict):
            raise CiError("CASE_SUMMARY_INVALID")
        if case.get("startCommitted") is not True:
            continue
        declarations = [item for item in case.get("artifacts", []) if isinstance(item, dict) and item.get("kind") == "summary"]
        if len(declarations) != 1 or not case.get("runId") or case["runId"] in children:
            raise CiError("CHILD_SUMMARY_DECLARATION_INVALID")
        declared = declarations[0]
        source = Path(declared.get("path") or "")
        source = (source if source.is_absolute() else project / source).resolve()
        if declared.get("referenceVersion") == 1:
            source = published_record_path(source, declared)
        matches = [item for item in exported.values() if Path(item["source"]).resolve() == source
                   and item["sha256"] == declared.get("sha256") == case.get("summarySha256")
                   and item["bytes"] == declared.get("bytes")
                   and item.get("artifactKind") == "summary"
                   and item.get("instanceId") == declared.get("instanceId") == str(case.get("caseInstanceId")) + "/"]
        if len(matches) != 1:
            raise CiError("CHILD_SUMMARY_EXPORT_MISSING_OR_MISMATCHED")
        child = exported_value(matches[0], Path(matches[0]["path"]))
        if (not isinstance(child, dict) or child.get("version") != 1 or child.get("runId") != case["runId"]
                or child.get("operationId") != summary.get("operationId")):
            raise CiError("CHILD_SUMMARY_IDENTITY_MISMATCH")
        row_result = _rows_result(child)
        if (_outcome(child.get("outcome")) != _outcome(case.get("originalStatus"))
                or not _summary_dimension_values_match(case, child)):
            raise CiError("CHILD_SUMMARY_RESULT_MISMATCH")
        if case.get("expectedFailureMatched") is True:
            if not _expected_child_verified(case, child):
                raise CiError("CHILD_SUMMARY_EXPECTED_ERROR_RELEASE_UNVERIFIED")
            # Exact declared codes (including secondary faults) are checked with the
            # original authored plan by classify_result after all hashes are verified.
        else:
            rows = child.get("cases")
            if child.get("unresolvedResources") or (isinstance(rows, list) and any(
                    isinstance(row, dict) and row.get("cleanupState") not in _VERIFIED for row in rows)):
                raise CiError("CHILD_SUMMARY_CLEANUP_UNVERIFIED")
            if row_result == 2:
                raise CiError("CHILD_SUMMARY_INFRASTRUCTURE_UNVERIFIED")
            if _outcome(child.get("outcome")) in _PASSED and row_result != 0:
                raise CiError("CHILD_SUMMARY_RESULT_MISMATCH")
        children[case["runId"]] = child
    return children


def export_artifacts(artifacts: dict, project: Path, destination: Path) -> dict:
    """Copy declared reports and explicitly referenced journal dependencies; never scan directories."""
    destination.mkdir(parents=True, exist_ok=True)
    exported = {}
    copied = {}
    # Report bytes are immutable evidence. Preserve verified sibling links rather than rewriting Markdown.
    details = {}
    detail_name = r"round-timings(?:-[0-9a-f]{64})?\.csv"
    root = project.resolve()
    # Verify/publish detail tables before any referring Markdown. Keep original receipt indices.
    entries = enumerate(artifacts.items())
    for index, (name, item) in sorted(entries, key=lambda e: not (
            isinstance(e[1][1], dict) and e[1][1].get("artifactKind") == "roundTimings")):
        if not isinstance(item, dict) or item.get("kind") != "file":
            continue
        if item.get("error") or not item.get("path") or not item.get("sha256"):
            raise CiError("Artifact declaration is incomplete: " + name)
        source = Path(item["path"])
        source = (source if source.is_absolute() else root / source).resolve()
        try:
            source.relative_to(root)
        except ValueError:
            raise CiError("Artifact escapes the verified project: " + name) from None
        if item.get("referenceVersion") == 1:
            source = published_record_path(source, item)
        size, digest = item.get("bytes"), str(item["sha256"]).lower()
        # One verified read per declared range/file in this export, never across operations.
        identity = (os.path.normcase(str(source)), digest, size, *(item.get(k) for k in RECORD_FIELDS))
        target = copied.get(identity)
        if target is None:
            if item.get("referenceVersion") == 2:
                target = destination / (f"{index:03d}-" + source.name)
                if target.resolve() == source: raise CiError("Artifact output would overwrite its source.")
                # Publish only a completely verified slice. Preserve existing output on a bad source.
                import tempfile
                with tempfile.NamedTemporaryFile(dir=destination, delete=False) as sink:
                    staging = Path(sink.name)
                    try:
                        console_range(source, item, sink)
                        sink.close()
                        staging.replace(target)
                    finally:
                        sink.close()
                        staging.unlink(missing_ok=True)
                copied[identity] = target
            elif item.get("referenceVersion") == 1:
                content = read_record(source, item)  # Verifies length, SHA-256 and record identity together.
            else:
                content = source.read_bytes()
                if hashlib.sha256(content).hexdigest() != digest or len(content) != size:
                    raise CiError("Artifact integrity mismatch: " + name)
            if item.get("referenceVersion") != 2:
                target = destination / (f"{index:03d}-" + source.name)
                if item.get("artifactKind") == "roundTimings":
                    if not re.fullmatch(detail_name, source.name):
                        raise CiError("Unexpected round timing detail filename.")
                    target = destination / source.name
                    if source.name in details and details[source.name] != source:
                        raise CiError("Conflicting timing detail declaration.")
                    if target.is_symlink() or (target.exists() and target.read_bytes() != content):
                        raise CiError("Timing detail export conflict.")
                    details[source.name] = source
                elif item.get("artifactKind") in ("caseMarkdown", "suiteMarkdown"):
                    for link in re.findall(r"\[查看全部 [0-9]+ 轮明细\]\((" + detail_name + r")\)", content.decode("utf-8-sig")):
                        if details.get(link) != source.parent / link:
                            raise CiError("Missing declared round timing detail for exported report.")
                if target.resolve() == source:
                    raise CiError("Artifact output would overwrite its source.")
                target.write_bytes(content)
                copied[identity] = target
        exported[name] = {"path": str(target), "exportRelativePath": target.name,
                          "source": str(source), "sourceRelativePath": source.relative_to(root).as_posix(),
                          "sourcePathComparison": "windows" if os.name == "nt" else "ordinal",
                          "sha256": digest, "bytes": size}
        for field in ("artifactKind", "instanceId", "firstLine", "lastLine", *RECORD_FIELDS):
            if field in item:
                exported[name][field] = item[field]
    # Format 4 pointers name the journal, which names its plan and resource markers.
    # These trusted execution files have no content hashes. Export them once, only
    # after the caller has observed the original operation's terminal result.
    for item in list(exported.values()):
        if item.get("artifactKind") != "executionCheckpoint":
            continue
        pointer = exported_value(item, Path(item["path"]))
        if pointer.get("storageFormatVersion") not in (4, 5):
            continue
        def export_dependency(source_name):
            source = Path(source_name).resolve()
            try:
                relative = source.relative_to(root).as_posix()
            except ValueError:
                raise CiError("Journal dependency escapes the verified project") from None
            previous = exported.get("journal:" + relative)
            if previous is not None:
                # Each Case reconstructs a different journal sequence from the same exported snapshot.
                return Path(previous["path"]).read_text(encoding="utf-8")
            content = source.read_bytes()
            target = destination / (f"{len(exported):03d}-" + source.name)
            if target.resolve() == source:
                raise CiError("Artifact output would overwrite its source.")
            target.write_bytes(content)
            exported["journal:" + relative] = {
                "path": str(target), "exportRelativePath": target.name, "source": str(source),
                "sourceRelativePath": relative, "sourcePathComparison": "windows" if os.name == "nt" else "ordinal",
                "bytes": len(content), "artifactKind": "executionDependency"}
            return content.decode("utf-8")
        _read_execution_journal(pointer, export_dependency)
    verify_evidence_references(exported)
    return exported


def _read_execution_journal(pointer: dict, read_text) -> dict:
    """Reconstruct trusted frozen data; this does not authorize any execution."""
    journal = pointer["journal"].replace("\\", "/")
    directory = str(PurePosixPath(journal).parent)
    lines = iter(read_text(journal).splitlines())
    header = json.loads(next(lines))
    if header["plan"] != ("plan.json" if pointer.get("storageFormatVersion") == 5 else "execution-plan.json"):
        raise CiError("EVIDENCE_JOURNAL_PLAN_PATH")
    plan = json.loads(read_text(directory + "/" + header["plan"]))
    entities = {}
    sequence = 0
    for line in lines:
        record = json.loads(line)
        if pointer.get("seq", 0) and record["seq"] > pointer["seq"]:
            break
        sequence = record["seq"]
        for update in record["updates"]:
            entity = entities.setdefault(update["id"], {})
            for key, value in update.items():
                if key == "data":
                    entity.setdefault("data", {}).update(value)
                elif key == "removeData":
                    for removed in value:
                        entity.get("data", {}).pop(removed, None)
                else:
                    entity[key] = value
    resources = {}
    if pointer.get("storageFormatVersion") == 5:
        for line in read_text(directory + "/resources.jsonl").splitlines():
            event = json.loads(line)
            if event["seq"] > sequence:
                break
            resources[event["resourceId"]] = event["value"]
    for entity in entities.values():
        for field in ("resourceRef", "reportRef"):
            marker = entity.get(field)
            if not marker or marker in resources:
                continue
            if pointer.get("storageFormatVersion") == 5:
                raise CiError("EVIDENCE_RESOURCE_REFERENCE_UNRESOLVED: " + marker)
            path = directory + "/resources/" + quote(marker, safe="") + ".jsonl"
            found = False
            for line in read_text(path).splitlines():
                event = json.loads(line)
                if event["seq"] > sequence:
                    break
                resources[marker] = event["value"]
                found = True
            if not found:
                raise CiError("EVIDENCE_RESOURCE_REFERENCE_UNRESOLVED: " + marker)
    for marker, value in resources.items():
        if not isinstance(value, dict) or "reportDraftRef" not in value:
            continue
        draft_id = value["reportDraftRef"]
        run_id, suffix = marker.rsplit("/", 1) if "/" in marker else ("", "")
        if suffix != "evidence" or not isinstance(draft_id, str) or "reportCommitJson" in value:
            raise CiError("EVIDENCE_REPORT_DRAFT_INVALID")
        draft = resources.get(draft_id)
        body = draft.get("json") if isinstance(draft, dict) else None
        if not isinstance(body, str) or not body or draft_id != run_id + "/report-draft/" + hashlib.sha256(body.encode("utf-8")).hexdigest():
            raise CiError("EVIDENCE_REPORT_DRAFT_INVALID")
        value["reportCommitJson"] = body
        del value["reportDraftRef"]
    return {"header": header, "plan": plan, "seq": sequence, "entities": entities, "resources": resources}


def read_exported_execution_journal(pointer: dict, exported: dict, export_root: Path | None = None) -> dict:
    """Read a relocated format 4 export using its path map, without the original project."""
    def read_text(source):
        def matches(item):
            original = item["source"].replace("\\", "/")
            return original.lower() == source.lower() if item.get("sourcePathComparison") == "windows" else original == source
        paths = {_exported_path(item, export_root) for item in exported.values() if matches(item)}
        if len(paths) != 1:
            raise CiError("EVIDENCE_REFERENCE_MISSING_OR_AMBIGUOUS: " + source)
        return paths.pop().read_text(encoding="utf-8")
    return _read_execution_journal(pointer, read_text)


def _exported_path(item: dict, export_root: Path | None = None) -> Path:
    if export_root is None:
        return Path(item["path"])
    relative = item.get("exportRelativePath")
    if (not isinstance(relative, str) or not relative or relative in {".", ".."}
            or any(char in relative for char in "/\\:")):
        raise CiError("EVIDENCE_EXPORT_PATH_INVALID")
    root = export_root.resolve()
    path = (root / relative).resolve()
    if path.parent != root:
        raise CiError("EVIDENCE_EXPORT_PATH_INVALID")
    return path


def _validate_export_reference(reference: dict) -> None:
    if (not isinstance(reference, dict) or set(reference) != {"path", "bytes", "sha256"}
            or not isinstance(reference["path"], str) or "\\" in reference["path"] or ":" in reference["path"]
            or any(part in ("", ".", "..") for part in reference["path"].split("/"))
            or type(reference["bytes"]) is not int or reference["bytes"] < 0
            or not isinstance(reference["sha256"], str) or len(reference["sha256"]) != 64
            or any(char not in "0123456789abcdef" for char in reference["sha256"])):
        raise CiError("EVIDENCE_REFERENCE_INVALID")


def _same_export_source(item: dict, path: str) -> bool:
    source = item.get("sourceRelativePath")
    comparison = item.get("sourcePathComparison", "ordinal")
    if comparison == "windows":
        return isinstance(source, str) and source.lower() == path.lower()
    return comparison == "ordinal" and source == path


def resolve_exported_reference(reference: dict, exported: dict, export_root: Path | None = None) -> Path:
    """Resolve original project-relative paths through the export map without changing signed bytes."""
    _validate_export_reference(reference)
    # Retain source filesystem semantics in the map, including when read offline on
    # another OS. Windows may report a different casing than the signed reference.
    matches = [item for item in exported.values() if _same_export_source(item, reference["path"])
               and item.get("bytes") == reference["bytes"] and item.get("sha256") == reference["sha256"]]
    paths = {_exported_path(item, export_root) for item in matches}
    if len(paths) != 1:
        raise CiError("EVIDENCE_REFERENCE_MISSING_OR_AMBIGUOUS: " + reference["path"])
    path = Path(paths.pop())
    content = path.read_bytes()
    if len(content) != reference["bytes"] or hashlib.sha256(content).hexdigest() != reference["sha256"]:
        raise CiError("EVIDENCE_REFERENCE_CHANGED: " + reference["path"])
    return path


def verify_evidence_references(exported: dict, export_root: Path | None = None) -> None:
    """Require the explicit transitive dependency inventory of compact checkpoints and policies."""
    def read(reference):
        return json.loads(resolve_exported_reference(reference, exported, export_root).read_text(encoding="utf-8"))

    seen = set()
    for item in exported.values():
        if item.get("artifactKind") != "executionCheckpoint" or item["path"] in seen:
            continue
        seen.add(item["path"])
        checkpoint = exported_value(item, _exported_path(item, export_root))
        if checkpoint.get("storageFormatVersion") == 2:
            continue
        if checkpoint.get("storageFormatVersion") in (4, 5):
            restored = read_exported_execution_journal(checkpoint, exported, export_root)
            for resource in restored["resources"].values():
                if not isinstance(resource, dict) or not resource.get("consolePolicyJson"):
                    continue
                policy = json.loads(resource["consolePolicyJson"])
                declarations = policy.get("captureArtifacts", [])
                if policy.get("version") == 3:
                    if len(declarations) != 1 or declarations[0].get("kind") != "consoleCapture.range": raise CiError("EVIDENCE_CAPTURE_RANGE")
                    dep = declarations[0]
                    if set(dep) != {"kind", "file", "offset", "firstLine", "lastLine"}:
                        raise CiError("EVIDENCE_CAPTURE_RANGE")
                    ref = dep["file"]
                    _validate_export_reference(ref)
                    if Path(ref["path"]).name != "unity.log": raise CiError("EVIDENCE_CAPTURE_RANGE_PATH")
                    matches = [i for i in exported.values() if i.get("recordId") == policy.get("sessionId") and i.get("runId") == policy.get("runId") and i.get("referenceVersion") == 2
                               and _same_export_source(i, ref["path"]) and i.get("sha256") == ref["sha256"] and i.get("bytes") == ref["bytes"]
                               and all(i.get(k) == dep.get(k) for k in ("offset", "firstLine", "lastLine"))]
                    paths = {_exported_path(i, export_root) for i in matches}
                    if len(paths) != 1: raise CiError("EVIDENCE_CAPTURE_RANGE_MISSING")
                    n, _ = console_range(paths.pop(), matches[0], exported=True)
                    if not 0 <= policy["fromSequenceInclusive"] <= policy["toSequenceExclusive"] <= n: raise CiError("EVIDENCE_CAPTURE_RANGE_COUNT")
                    continue
                manifests = []
                for dependency in declarations:
                    path = resolve_exported_reference(dependency["file"], exported, export_root)
                    if dependency["kind"] == "consoleCapture.manifest":
                        manifests.append((dependency["file"], path))
                for declaration, path in manifests:
                    manifest = json.loads(path.read_bytes())
                    if manifest.get("artifactLayoutVersion") != 3:
                        continue
                    summaries = [d["file"] for d in declarations if d["kind"] == "consoleCapture.summary"]
                    segments = [d["file"] for d in declarations if d["kind"] == "consoleCapture.segment"]
                    if (len(manifests) != 1 or summaries != [declaration] or manifest.get("active") is not False
                            or not manifest.get("finishedAtUtcMs") or manifest.get("lastError")
                            or manifest.get("sessionId") != policy.get("sessionId") or manifest.get("ownerId") != policy.get("runId")
                            or manifest.get("segmentCount") != len(segments)):
                        raise CiError("EVIDENCE_CAPTURE_INVENTORY")
                    if not segments and (any(manifest.get(k) != 0 for k in ("totalCount", "nextSequence", "droppedCount", "fileBytes"))
                            or manifest.get("sha256") != hashlib.sha256(b"").hexdigest()
                            or policy.get("fromSequenceInclusive") != 0 or policy.get("toSequenceExclusive") != 0):
                        raise CiError("EVIDENCE_EMPTY_CAPTURE_UNVERIFIED")
            continue
        if checkpoint.get("storageFormatVersion") != 3:
            raise CiError("EVIDENCE_CHECKPOINT_VERSION")
        manifest = read(checkpoint.get("acceptedPlanRef"))
        suite = checkpoint.get("suite", {})
        if (manifest.get("version") != 1 or manifest.get("kind") != "flow.accepted-plan"
                or manifest.get("suiteRunId") != suite.get("suiteRunId")
                or manifest.get("operationId") != suite.get("operationId")
                or manifest.get("planHash") != suite.get("planHash")):
            raise CiError("EVIDENCE_PLAN_IDENTITY")
        resolve_exported_reference(manifest.get("plan"), exported, export_root)
        resolve_exported_reference(manifest.get("sourceMap"), exported, export_root)
        if manifest["plan"]["sha256"] != suite.get("planHash"):
            raise CiError("EVIDENCE_PLAN_HASH")
        child = checkpoint.get("activeChild")
        if child is None:
            continue
        header = child.get("header", {})
        if child.get("reportSummaryRef") is not None:
            summary = read(child["reportSummaryRef"])
            if (summary.get("runId") != header.get("runId") or summary.get("operationId") != suite.get("operationId")
                    or summary.get("outcome") != header.get("status")):
                raise CiError("EVIDENCE_SUMMARY_IDENTITY")
        if child.get("consolePolicyRef") is not None:
            policy = read(child["consolePolicyRef"])
            if (policy.get("version") != 2 or policy.get("runId") != header.get("runId")
                    or policy.get("sessionId") != header.get("captureSessionId")
                    or policy.get("fromSequenceInclusive") != header.get("captureStartSequence")
                    or policy.get("toSequenceExclusive") != header.get("captureEndSequence")):
                raise CiError("EVIDENCE_POLICY_IDENTITY")
            inventory = policy.get("captureArtifacts")
            if not isinstance(inventory, list):
                raise CiError("EVIDENCE_CAPTURE_INVENTORY")
            for dependency in inventory:
                if not isinstance(dependency, dict) or dependency.get("kind") not in {
                        "consoleCapture.manifest", "consoleCapture.summary", "consoleCapture.segment"}:
                    raise CiError("EVIDENCE_CAPTURE_INVENTORY")
                resolve_exported_reference(dependency.get("file"), exported, export_root)


def same_identity(left, right) -> bool:
    return json.dumps(left, sort_keys=True, ensure_ascii=False, allow_nan=False) == json.dumps(right, sort_keys=True, ensure_ascii=False, allow_nan=False)


def plan_identity(plan: dict) -> dict:
    """Ordered authored Cases/selections/inputs; no invented defaults or selection slicing."""
    cases = plan.get("caseDefinitions")
    _, selections = authored_selection(plan)
    if ("suite" in plan and "selection" in plan
            or not isinstance(cases, list) or not cases or not isinstance(selections, list) or not selections
            or any(not isinstance(c, dict) or not c.get("caseId") for c in cases)
            or any(not isinstance(row, dict) or not {"selectionId", "caseId", "inputs"} <= set(row)
                   or set(row) - {"selectionId", "caseId", "inputs", "subtitle", "tier"}
                   or not valid_selection_tier(row.get("tier", 0))
                   or ("subtitle" in row and not isinstance(row["subtitle"], str))
                   or not row["selectionId"] or not isinstance(row["inputs"], dict) for row in selections)):
        raise CiError("FLOW_SMOKE_SELECTION_INVALID")
    case_ids = [case["caseId"] for case in cases]
    if (len(case_ids) != len(set(case_ids)) or len(selections) != len({row["selectionId"] for row in selections})
            or any(row["caseId"] not in case_ids for row in selections)):
        raise CiError("FLOW_SMOKE_SELECTION_INVALID")
    identity_rows = [{key: row[key] for key in ("selectionId", "caseId", "inputs")} for row in selections]
    return json.loads(json.dumps({"caseIds": case_ids, "selection": identity_rows}, allow_nan=False))


async def run_session(session, job: dict, project: str, output: Path, observe_timeout: float = 3600,
                      poll_interval: float = 1, expected_identity: dict | None = None, resume: dict | None = None) -> int:
    output.mkdir(parents=True, exist_ok=True)
    evidence = {"version": 1, "operationId": "", "exitCode": 2, "job": job, "expectedIdentity": expected_identity}
    timing = _ClientTiming()
    first_write = True

    async def save():
        nonlocal first_write
        evidence["clientTiming"] = timing.snapshot()
        with timing.measure("evidenceWrite"):
            await asyncio.to_thread(_publish_receipt, output, evidence, first_write=first_write, resume=resume)
        first_write = False

    async def call(name, args):
        with timing.measure("rpc/" + name):
            response = _payload(await session.call_tool("unity_tool_call", {"toolName": name, "args": args}))
        return response

    try:
        with timing.measure("initialize"):
            await session.initialize()
        with timing.measure("discovery"):
            discovery = _payload(await session.call_tool("unity_tools_find", {"query": "unity_automation_tests_catalog", "limit": 5}))
        _data(discovery)
        status = _data(await call("unity_mcp_status", {"forceFresh": True, "includeCapabilities": False}))
        actual = (status.get("paths") or {}).get("unityProjectAbsolute")
        if not actual or os.path.normcase(str(Path(actual).resolve())) != os.path.normcase(str(Path(project).resolve())):
            raise CiError("PROJECT_IDENTITY_MISMATCH")
        if status.get("connected") is not True or status.get("serverReady") is not True:
            raise CiError("EDITOR_NOT_READY")
        lifecycle = (status.get("bootstrapReceipt") or {}).get("serverLifecycleId")
        if resume is not None:
            _validate_resume(resume, job, actual, expected_identity)
            if resume.get("serverLifecycleId") and resume["serverLifecycleId"] != lifecycle:
                raise CiError("RESUME_SERVER_LIFETIME_MISMATCH")
            evidence = dict(resume, exitCode=2)
        elif lifecycle:
            evidence["serverLifecycleId"] = lifecycle
        evidence["project"] = actual
        if resume is None:
            evidence["catalog"] = _data(await call("unity_automation_tests_catalog", {}))
            validation = await call("unity_operation_validate", {"jobSpec": job})
            evidence["validation"] = validation
            await save()
            normalized = _data(validation).get("normalizedJobSpec")
            if not isinstance(normalized, dict):
                raise CiError("VALIDATION_CONTRACT_INVALID")
            if expected_identity is not None and not same_identity(plan_identity(normalized.get("flowPlan", {})), expected_identity):
                raise CiError("FLOW_SMOKE_SELECTION_CHANGED")
            evidence["sendState"] = "sent_unknown"
            evidence["observationDeadlineUtcMs"] = int((time.time() + observe_timeout) * 1000)
            await save()  # Persist intent before the only start call. Lost responses are never replayed.
            start = await call("unity_operation_start", {"jobSpec": normalized})
            evidence["start"] = start
            start_data = start.get("data") or ((start.get("error") or {}).get("detail") or {})
            operation_id = start_data.get("operationId") if isinstance(start_data, dict) else None
            evidence["operationId"] = operation_id or ""
            evidence["originalRunId"] = start_data.get("runId") if isinstance(start_data, dict) else None
            evidence["sendState"] = "response_received"
            await save()
            if not operation_id:
                _data(start)
                raise CiError("START_IDENTITY_UNKNOWN; start was not retried")
        else:
            operation_id = evidence["operationId"]
        original_run = evidence.get("originalRunId")
        remaining_original = (evidence.get("observationDeadlineUtcMs", 0) / 1000) - time.time()
        if remaining_original <= 0:
            raise CiError("ORIGINAL_OBSERVATION_DEADLINE_EXPIRED")
        deadline = time.monotonic() + remaining_original
        while True:
            if time.monotonic() >= deadline:
                raise CiError("OBSERVATION_TIMEOUT; original operation was not restarted or canceled")
            state = _data(await call("unity_operation_status", {"operationId": operation_id,
                                "detailLevel": "standard", "maxTailChars": 2000}))
            if state.get("operationId") != operation_id:
                raise CiError("OPERATION_IDENTITY_MISMATCH")
            for observed_run in (state.get("runId"), (state.get("lastStatusData") or {}).get("runId")):
                if observed_run:
                    if original_run and original_run != observed_run:
                        raise CiError("RUN_IDENTITY_MISMATCH")
                    original_run = observed_run
                    evidence["originalRunId"] = original_run
            evidence["state"] = state
            await save()
            if state.get("terminal") is True:
                break
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise CiError("OBSERVATION_TIMEOUT; original operation was not restarted or canceled")
            with timing.measure("pollSleep"):
                await asyncio.sleep(min(poll_interval, remaining))
        collection = _data(await call("unity_operation_collect_artifacts", {"operationId": operation_id,
                            "detailLevel": "standard", "maxTailChars": 2000}))
        evidence["collection"] = collection
        if collection.get("operationId") != operation_id:
            raise CiError("ARTIFACT_OPERATION_IDENTITY_MISMATCH")
        if collection.get("artifactErrors"):
            raise CiError("ARTIFACT_COLLECTION_FAILED")
        with timing.measure("artifactExportAndHashVerify"):
            exported = export_artifacts(collection.get("artifacts") or {}, Path(actual), output / "artifacts")
        evidence["exported"] = exported
        summary_item = exported.get("summary")
        summary = exported_value(summary_item, Path(summary_item["path"])) if summary_item else None
        if not isinstance(summary, dict) or summary.get("operationId") != operation_id:
            raise CiError("SUMMARY_OPERATION_IDENTITY_MISMATCH")
        summary_run = summary.get("suiteRunId") or summary.get("runId")
        if not original_run or original_run != summary_run:
            raise CiError("SUMMARY_RUN_IDENTITY_MISMATCH")
        if expected_identity is not None:
            rows = summary.get("caseRuns")
            expected_rows = expected_identity["selection"]
            if (not isinstance(rows, list) or len(rows) != len(expected_rows)
                    or [row.get("rowId") for row in rows] != [row["selectionId"] for row in expected_rows]
                    or [row.get("caseId") for row in rows] != [row["caseId"] for row in expected_rows]
                    or any(_outcome(row.get("status")) == "skipped" for row in rows)):
                raise CiError("FLOW_SMOKE_TERMINAL_SELECTION_CHANGED")
        evidence.pop("error", None)
        with timing.measure("childSummaryVerify"):
            child_summaries = verify_child_summaries(summary, exported, Path(actual))
        validated = ((evidence.get("validation") or {}).get("data") or {}).get("normalizedJobSpec") or {}
        evidence["exitCode"] = classify_result(state, summary, child_summaries,
            authored_plan=job.get("flowPlan"), expected_plan_hash=validated.get("expectedPlanHash"))
    except _ReceiptWriteError:
        raise
    except Exception as exc:
        traceback.print_exception(exc)
        if resume is not None and "project" not in evidence:
            # An unsuccessful reattachment cannot replace its input with a preflight error.
            if (output / "ci-result.json").exists():
                return 2
        evidence["error"] = str(exc)
        evidence["exitCode"] = 2
    await save()
    return evidence["exitCode"]


async def run(url: str, job: dict, project: str, output: Path, observe_timeout: float = 3600,
              expected_identity: dict | None = None, resume: dict | None = None) -> int:
    parsed = urlsplit(url)
    if parsed.scheme not in {"http", "https"} or parsed.path.rstrip("/") != "/mcp" or parsed.username or parsed.password:
        raise CiError("Use a Streamable HTTP /mcp endpoint without embedded credentials.")
    async with streamable_http_client(url) as (read, write, _):
        async with ClientSession(read, write) as session:
            return await run_session(session, job, project, output, observe_timeout, expected_identity=expected_identity, resume=resume)


def archive_export(receipt_path: Path, target: Path) -> None:
    """Archive only a retained CI export's declared files, without contacting the Editor."""
    receipt = json.loads(receipt_path.read_text(encoding="utf-8-sig"))
    exported = receipt.get("exported") if isinstance(receipt, dict) else None
    if not isinstance(exported, dict) or not exported:
        raise CiError("EVIDENCE_ARCHIVE_EXPORT_REQUIRED")
    root = receipt_path.parent / "artifacts"
    verify_evidence_references(exported, root)
    fields = ("source", "sourceRelativePath", "sourcePathComparison", "artifactKind", "instanceId", *RECORD_FIELDS)
    portable = {}
    files = {}
    for key, item in exported.items():
        path = _exported_path(item, root)
        name = "artifacts/" + item["exportRelativePath"]
        if path.name != item["exportRelativePath"] or type(item.get("bytes")) is not int or item["bytes"] < 0:
            raise CiError("EVIDENCE_ARCHIVE_FILE_INVALID")
        # A legacy journal dependency declares size only; the archive records its own hash.
        identity = (name, path, item["bytes"], item.get("sha256"))
        existing = files.setdefault(name.casefold(), identity)
        if existing != identity:
            raise CiError("EVIDENCE_ARCHIVE_FILE_CONFLICT")
        portable[key] = {field: item[field] for field in fields if field in item}
        portable[key].update(path=name, exportRelativePath=item["exportRelativePath"], bytes=item["bytes"])
    stream = target.open("xb")
    try:
        with stream, ZipFile(stream, "w", compression=ZIP_DEFLATED) as archive:
            hashes = {}
            for name, path, size, declared_hash in files.values():
                digest = hashlib.sha256()
                seen = 0
                with path.open("rb") as source, archive.open(name, "w", force_zip64=True) as entry:
                    for block in iter(lambda: source.read(64 * 1024), b""):
                        seen += len(block)
                        if seen > size:
                            raise CiError("EVIDENCE_ARCHIVE_FILE_CHANGED")
                        digest.update(block)
                        entry.write(block)
                actual_hash = digest.hexdigest()
                if seen != size or (declared_hash is not None and actual_hash != declared_hash):
                    raise CiError("EVIDENCE_ARCHIVE_FILE_CHANGED")
                hashes[name] = actual_hash
            for item in portable.values():
                item["sha256"] = hashes[item["path"]]
            archive.writestr("report-artifacts.json", json.dumps({"version": 1, "operationId": receipt.get("operationId"),
                "exitCode": receipt.get("exitCode"), "exported": portable}, ensure_ascii=False, indent=2) + "\n")
    except BaseException:
        target.unlink()
        raise


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--url", default="http://127.0.0.1:8011/mcp")
    parser.add_argument("--project")
    actions = parser.add_mutually_exclusive_group(required=True)
    actions.add_argument("--job", type=Path, help="JSON containing a FlowPlan v2 jobSpec.flowPlan")
    actions.add_argument("--archive-receipt", type=Path, help="Package the verified artifacts beside an existing ci-result.json into --output ZIP")
    parser.add_argument("--resume", type=Path, help="With --job, observe a saved CI receipt under its original deadline. Never submit another Start.")
    parser.add_argument("--output", required=True, type=Path)
    parser.add_argument("--observe-timeout", type=float, default=3600)
    args = parser.parse_args()
    if args.archive_receipt is not None:
        if args.resume is not None:
            parser.error("--resume is only valid with --job")
        try:
            archive_export(args.archive_receipt, args.output)
            return 0
        except (OSError, ValueError, CiError) as exc:
            print(str(exc), file=sys.stderr)
            return 2
    if not args.project:
        parser.error("--project is required with --job")
    result = args.output / "ci-result.json"
    interruption = args.output / "ci-interruption.json"
    if any(path.exists() for path in (result, args.output / "ci-result.tmp", interruption)):
        print("CI_OUTPUT_ALREADY_USED: choose a fresh --output directory. Use --resume to observe original work.", file=sys.stderr)
        return 2
    try:
        if not math.isfinite(args.observe_timeout) or args.observe_timeout <= 0:
            raise CiError("Observation timeout must be finite and positive.")
        job = json.loads(args.job.read_text(encoding="utf-8-sig"))
        if not isinstance(job, dict) or "flowPlan" not in job or any(k in job for k in ("stepPlan", "suitePlan")):
            raise CiError("Provide a current flowPlan only; retired plans are unsupported.")
        resume = None
        if args.resume is not None:
            resume = json.loads(args.resume.read_text(encoding="utf-8-sig"))
            if not isinstance(resume, dict):
                raise CiError("RESUME_ORIGINAL_IDENTITY_REQUIRED")
        return asyncio.run(run(args.url, job, args.project, args.output, args.observe_timeout, resume=resume))
    except (Exception, KeyboardInterrupt) as exc:
        # TaskGroup teardown can fail even after run_session saved a full receipt.
        # Never replace either the last committed evidence or a pending Start response.
        traceback.print_exception(exc)
        try:
            args.output.mkdir(parents=True, exist_ok=True)
            path = interruption if result.exists() or (args.output / "ci-result.tmp").exists() else result
            with path.open("x", encoding="utf-8") as stream:
                json.dump({"exitCode": 2, "error": "".join(traceback.format_exception_only(exc)).strip(),
                           "details": "".join(traceback.format_exception(exc))}, stream, ensure_ascii=False, indent=2)
        except OSError as write_error:
            traceback.print_exception(write_error)
        return 2


if __name__ == "__main__":
    raise SystemExit(main())
