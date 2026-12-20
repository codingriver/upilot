#!/usr/bin/env python3
"""Reuse the completed two-platform quality workflow for the checked source."""
from __future__ import annotations

import argparse
import ast
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
import hashlib
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
WORKFLOW = ".github/workflows/quality-check.yml"
PLATFORMS = ("ubuntu-latest", "windows-latest")


def command(args: list[str], timeout: float = 30) -> str:
    try:
        result = subprocess.run(args, capture_output=True, text=True, encoding="utf-8",
                                errors="replace", timeout=timeout, check=False)
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise ValueError(f"Could not observe {args[0]}: {type(exc).__name__}") from exc
    if result.returncode:
        detail = result.stderr.strip()
        for name in ("GH_TOKEN", "GITHUB_TOKEN"):
            token = os.environ.get(name, "")
            if token:
                detail = detail.replace(token, "<redacted>")
        raise ValueError(f"{args[0]} failed with exit code {result.returncode}: {detail}")
    return result.stdout


def api(path: str, timeout: float = 30) -> dict:
    result = json.loads(command(["gh", "api", path], timeout))
    if not isinstance(result, dict):
        raise ValueError("GitHub API returned an unexpected response")
    return result


def timestamp(value: object) -> datetime:
    if not isinstance(value, str):
        raise ValueError("CI evidence is missing a timestamp")
    result = datetime.fromisoformat(value.replace("Z", "+00:00"))
    if result.tzinfo is None:
        raise ValueError("CI evidence timestamp has no timezone")
    return result


def expected_contracts() -> list[str]:
    source = ROOT / "upilotserver~/scripts/check_release_quality.py"
    module = ast.parse(source.read_text(encoding="utf-8"), filename=str(source))
    assignments = [node for node in module.body if isinstance(node, ast.Assign)
                   and any(isinstance(target, ast.Name) and target.id == "CONTRACT_TESTS"
                           for target in node.targets)]
    if len(assignments) != 1:
        raise ValueError("The source quality contract selection is ambiguous")
    value = ast.literal_eval(assignments[0].value)
    if (not isinstance(value, (tuple, list)) or not value
            or not all(isinstance(item, str) for item in value) or len(set(value)) != len(value)):
        raise ValueError("The source quality contract selection is invalid")
    return list(value)


def validate_run(run: dict, repository: str, source: str) -> None:
    if (run.get("path") != WORKFLOW or run.get("event") not in ("push", "workflow_dispatch")
            or run.get("head_branch") != "main" or run.get("head_sha") != source
            or (run.get("repository") or {}).get("full_name") != repository
            or (run.get("head_repository") or {}).get("full_name") != repository):
        raise ValueError("CI run is not the trusted main-branch quality workflow for the source commit")


def verify_report(directory: Path, source: str, contracts: list[str]) -> dict:
    reports = list(directory.rglob("quality.json"))
    if len(reports) != 1:
        raise ValueError("CI artifact must contain exactly one quality report")
    path = reports[0]
    content = path.read_bytes()
    digest = hashlib.sha256(content).hexdigest()
    if path.with_suffix(".json.sha256").read_text(encoding="ascii").strip() != digest:
        raise ValueError("CI quality report hash does not match its sidecar")
    report = json.loads(content)
    before, after = report.get("sourceIdentity"), report.get("sourceIdentityAfter")
    if (report.get("passed") is not True or report.get("sourceUnchanged") is not True
            or not isinstance(before, dict) or before != after or before.get("sourceCommit") != source
            or before.get("scope") != "package-code-tests-skills-workflows-v3"
            or not re.fullmatch(r"[0-9a-f]{64}", str(before.get("sourceSha256") or ""))
            or type(before.get("fileCount")) is not int or before["fileCount"] <= 0):
        raise ValueError("CI quality report has invalid or changed source identity")
    if report.get("testScope") != contracts:
        raise ValueError("CI quality report did not run the declared contract selection")
    documentation = report.get("documentation") or {}
    if documentation.get("checked") is not True or documentation.get("passed") is not True:
        raise ValueError("CI quality report has no successful documentation result")
    steps = report.get("steps")
    if not isinstance(steps, list) or [step.get("name") for step in steps] != ["contracts", "skill", "toolInventory"]:
        raise ValueError("CI quality report is missing a required quality step")
    for step, filename in zip(steps, ("contracts.log", "skill.log", "tools.json")):
        data = (path.parent / filename).read_bytes()
        if (step.get("exitCode") != 0 or step.get("bytes") != len(data)
                or step.get("sha256") != hashlib.sha256(data).hexdigest()):
            raise ValueError(f"CI quality step failed or its evidence differs: {step.get('name')}")
    xml = ET.fromstring((path.parent / "contracts.xml").read_bytes())
    suites = [xml] if xml.tag == "testsuite" else list(xml.findall("testsuite"))
    if not suites:
        raise ValueError("CI contract report has no test suite")
    counts = {key: sum(int(suite.get(key, "0")) for suite in suites)
              for key in ("tests", "errors", "failures", "skipped")}
    if counts["tests"] <= 0 or counts["errors"] or counts["failures"]:
        raise ValueError("CI contract report has no tests or contains failures")
    return {"reportSha256": digest, "sourceIdentity": before, "contracts": counts,
            "documentation": [{"checkId": item.get("checkId"), "status": item.get("status")}
                              for item in documentation.get("checks", [])]}


def observe_successful_run(repository: str, source: str, run_id: int | None,
                           attempt: int | None, timeout: int) -> dict:
    if not re.fullmatch(r"[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+", repository):
        raise ValueError("GITHUB_REPOSITORY is invalid")
    if not re.fullmatch(r"[0-9a-f]{40}", source):
        raise ValueError("Source commit must be a full lowercase SHA")
    if (run_id is None) != (attempt is None) or (run_id is not None and (run_id <= 0 or attempt <= 0)):
        raise ValueError("A pinned CI run ID and attempt must be supplied together")
    base = f"repos/{repository}/actions"
    deadline = time.monotonic() + timeout
    if run_id is None:
        listing = api(f"{base}/workflows/quality-check.yml/runs?head_sha={source}&branch=main&per_page=100")
        candidates = [run for run in listing.get("workflow_runs", [])
                      if run.get("event") in ("push", "workflow_dispatch") and run.get("head_sha") == source]
        if not candidates:
            raise ValueError("No source-bound main-branch quality run was found")
        candidates.sort(key=lambda run: (run.get("created_at", ""), int(run.get("id", 0))), reverse=True)
        run_id = int(candidates[0]["id"])
    while True:
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            raise ValueError(f"Timed out observing source quality run {run_id}")
        run = api(f"{base}/runs/{run_id}", min(30, remaining))
        validate_run(run, repository, source)
        current_attempt = run.get("run_attempt")
        if type(current_attempt) is not int or current_attempt <= 0:
            raise ValueError("CI run attempt is unknown")
        if attempt is not None and current_attempt != attempt:
            raise ValueError("The pinned CI run was rerun after its evidence was selected")
        if run.get("status") == "completed":
            if run.get("conclusion") != "success":
                raise ValueError(f"Source quality run {run_id} did not succeed: {run.get('conclusion')}")
            return {"sourceCommit": source, "qualityRunId": run_id,
                    "qualityRunAttempt": current_attempt, "qualityRunUrl": run.get("html_url", "")}
        if attempt is not None:
            raise ValueError("The pinned CI run is no longer complete")
        print(f"Waiting for source quality run {run_id}: {run.get('status')}", flush=True)
        time.sleep(min(5, max(0, deadline - time.monotonic())))


def verify(source: str, run_id: int | None, attempt: int | None, timeout: int) -> dict:
    started_check = time.monotonic()
    timings = {}
    repository = os.environ.get("GITHUB_REPOSITORY", "")
    receipt = observe_successful_run(repository, source, run_id, attempt, timeout)
    run_id, attempt = receipt["qualityRunId"], receipt["qualityRunAttempt"]
    base = f"repos/{repository}/actions"
    # All three resources are pinned to the selected run/attempt. Fetch them
    # concurrently, then retain the final run recheck after downloading evidence.
    with ThreadPoolExecutor(max_workers=3) as pool:
        resources = [pool.submit(api, path) for path in (
            f"{base}/runs/{run_id}/attempts/{attempt}",
            f"{base}/runs/{run_id}/attempts/{attempt}/jobs?per_page=100",
            f"{base}/runs/{run_id}/artifacts?per_page=100",
        )]
        attempt_info, job_listing, listing = [future.result() for future in resources]
    validate_run(attempt_info, repository, source)
    if (attempt_info.get("run_attempt") != attempt or attempt_info.get("status") != "completed"
            or attempt_info.get("conclusion") != "success"):
        raise ValueError("The selected CI attempt did not complete successfully")
    started = timestamp(attempt_info.get("run_started_at"))
    jobs = job_listing.get("jobs", [])
    for platform in PLATFORMS:
        matching = [job for job in jobs if job.get("name") == f"contracts ({platform})"]
        if len(matching) != 1 or matching[0].get("status") != "completed" or matching[0].get("conclusion") != "success":
            raise ValueError(f"The {platform} quality job did not succeed")
        for name in ("Check contracts and Skill pack", "Preserve source-bound quality evidence"):
            steps = [step for step in matching[0].get("steps", []) if step.get("name") == name]
            if len(steps) != 1 or steps[0].get("conclusion") != "success":
                raise ValueError(f"The {platform} quality job did not complete {name}")
    artifacts = listing.get("artifacts", [])
    if listing.get("total_count") != len(artifacts):
        raise ValueError("CI artifact listing is incomplete")
    contracts = expected_contracts()
    selected = {}
    for platform in PLATFORMS:
        name = f"upilot-quality-{platform}-{source}"
        matching = [item for item in artifacts if item.get("name") == name]
        if len(matching) != 1 or matching[0].get("expired") is not False:
            raise ValueError(f"CI artifact is missing, expired or ambiguous: {name}")
        artifact = matching[0]
        artifact_run = artifact.get("workflow_run") or {}
        if (artifact_run.get("id") != run_id or artifact_run.get("head_sha") != source
                or timestamp(artifact.get("created_at")) < started):
            raise ValueError(f"CI artifact does not belong to the selected attempt: {name}")
        selected[platform] = artifact
    evidence = {}
    timings["metadata"] = round(time.monotonic() - started_check, 3)
    temp_root = Path(tempfile.gettempdir()).resolve()
    with tempfile.TemporaryDirectory(prefix="upilot-release-ci-") as temporary:
        target = Path(temporary).resolve()
        if not target.is_relative_to(temp_root):
            raise ValueError("CI evidence directory is outside the temporary directory")
        download = ["gh", "run", "download", str(run_id), "--repo", repository, "--dir", str(target)]
        for platform in PLATFORMS:
            download.extend(["--name", selected[platform]["name"]])
        phase = time.monotonic()
        command(download, timeout=120)
        timings["download"] = round(time.monotonic() - phase, 3)
        phase = time.monotonic()
        for platform in PLATFORMS:
            artifact = selected[platform]
            evidence[platform] = verify_report(target / artifact["name"], source, contracts)
            evidence[platform]["artifactId"] = artifact.get("id")
        timings["reports"] = round(time.monotonic() - phase, 3)
    latest = api(f"{base}/runs/{run_id}")
    validate_run(latest, repository, source)
    if latest.get("run_attempt") != attempt or latest.get("status") != "completed" or latest.get("conclusion") != "success":
        raise ValueError("CI run changed while its evidence was being verified")
    timings["total"] = round(time.monotonic() - started_check, 3)
    return {"schemaVersion": 1, **receipt, "platforms": evidence,
            "timingsSeconds": timings}


def verify_unity_evidence(acceptance: str, release_tag: str) -> dict:
    if acceptance or release_tag:
        path = ROOT / "upilotserver~/src/upilot_mcp/release_evidence.py"
        spec = importlib.util.spec_from_file_location("_upilot_release_evidence", path)
        if spec is None or spec.loader is None:
            raise ValueError("Cannot load Unity release evidence verifier")
        verifier = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(verifier)
        marker = verifier.tag_acceptance_run(ROOT, release_tag) if release_tag else ""
        if acceptance or marker:
            return verifier.verify_release_evidence(ROOT, acceptance, release_tag=release_tag)
    return {"checked": False, "reason": "No acceptance run or tag marker supplied"}


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source-commit", required=True)
    parser.add_argument("--run-id", type=int)
    parser.add_argument("--run-attempt", type=int)
    parser.add_argument("--release-tag", default="")
    parser.add_argument("--timeout", type=int, default=600)
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--status-only", action="store_true", help="Select a successful CI attempt without reading artifacts")
    mode.add_argument("--output", type=Path, help="Write the full evidence verification report")
    args = parser.parse_args()
    try:
        if args.timeout <= 0:
            raise ValueError("CI observation timeout must be positive")
        acceptance = os.environ.get("UPILOT_ACCEPTANCE_RUN_ID", "").strip()
        if acceptance and not re.fullmatch(r"[0-9]+", acceptance):
            raise ValueError("Unity acceptance run ID must be numeric")
        if args.status_only:
            if args.release_tag:
                raise ValueError("--release-tag requires full evidence verification")
            repository = os.environ.get("GITHUB_REPOSITORY", "")
            result = observe_successful_run(repository, args.source_commit, args.run_id, args.run_attempt, args.timeout)
        else:
            result = verify(args.source_commit, args.run_id, args.run_attempt, args.timeout)
            result["unityEvidence"] = verify_unity_evidence(acceptance, args.release_tag)
            args.output.parent.mkdir(parents=True, exist_ok=True)
            args.output.write_text(json.dumps(result, indent=2) + "\n", encoding="utf-8", newline="\n")
        github_output = os.environ.get("GITHUB_OUTPUT")
        if github_output:
            with open(github_output, "a", encoding="utf-8", newline="\n") as stream:
                stream.write(f"quality_run_id={result['qualityRunId']}\n")
                stream.write(f"quality_run_attempt={result['qualityRunAttempt']}\n")
        summary = {key: result[key] for key in ("sourceCommit", "qualityRunId", "qualityRunAttempt", "qualityRunUrl")}
        print(json.dumps(summary if args.status_only else {**summary, "output": str(args.output)}))
        return 0
    except (OSError, ValueError, TypeError, KeyError, AttributeError, SyntaxError, subprocess.SubprocessError, ET.ParseError) as exc:
        print(f"ERROR: source CI evidence verification failed: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
