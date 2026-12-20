"""Native YAML smoke input adapter over the shared Flow CI client; no second poller."""
import json
import time
from pathlib import Path
from mcp import ClientSession
from mcp.client.streamable_http import streamable_http_client
from flow_test_acceptance import EvidenceCalls, data_of
from upilot_mcp import flow_ci
from upilot_mcp.client_probe import DiscoveryProxyClient
from flow_smoke_inputs import expected_identity, staged_sources, verify_prepare_reports

ROOT = Path(__file__).resolve().parents[2]

async def import_native(request, project, port):
    # The observation client redacts persisted evidence. In particular a source-map
    # key ending in confirmToken becomes a string; that evidence is not executable
    # plan input. Use the live official MCP reply without changing its declaration.
    async with streamable_http_client(f"http://127.0.0.1:{port}/mcp") as (read, write, _):
        async with ClientSession(read, write) as session:
            await session.initialize()
            client = DiscoveryProxyClient(session)
            status = data_of(await client.call("unity_tool_call", {
                "toolName": "unity_mcp_status", "args": {"forceFresh": True, "includeCapabilities": False}}))
            actual = status.get("paths", {}).get("unityProjectAbsolute")
            if (not actual or Path(actual).resolve() != project or status.get("connected") is not True
                    or status.get("serverReady") is not True):
                raise ValueError("Native import requires the exact connected project.")
            return await client.call("unity_tool_call", {"toolName": "unity_flow_yaml_import", "args": {"request": request}})

async def _run_source(manifest, output, port, budget, resume_path=None):
    deadline = time.monotonic() + budget
    items = manifest.get("flow", [])
    if not items:
        raise ValueError("Flow smoke requires at least one complete YAML source.")
    expected = expected_identity(items)
    destination = output
    destination.mkdir(parents=True, exist_ok=True)
    project = (ROOT / manifest["project"]).resolve()
    if resume_path is not None:
        original = json.loads(resume_path.read_text(encoding="utf-8"))
        if not flow_ci.same_identity(original.get("expectedIdentity"), expected) or not original.get("operationId"):
            raise ValueError("Resume requires the original operation and unchanged manifest identity.")
        job = original["job"]
    else:
        original = None
        call = EvidenceCalls("UPilotTest", port, output.name)
        status = data_of(await call("unity_mcp_status", {}))
        actual = status.get("paths", {}).get("unityProjectAbsolute")
        if (not actual or Path(actual).resolve() != project or status.get("connected") is not True
                or status.get("serverReady") is not True):
            raise ValueError("Canonical connected project identity is required before fixture preparation.")
        ready = data_of(await call("unity_ensure_ready", {}))
        ready = ready.get("executionState", ready)
        if not (ready.get("ready") is True and ready.get("authoritative") is True and ready.get("isStale") is False):
            raise ValueError("Fresh authoritative readiness is required before fixture preparation.")
        with staged_sources(items, project) as sources:
            request = {"contract": "upilot.flow.yaml-import/3", "sourceFormat": "native-yaml", "source": sources[0]}
            (destination / "import-request.json").write_text(json.dumps(request, ensure_ascii=False, indent=2), encoding="utf-8")
            response = await import_native(request, project, port)
            (destination / "import-response.json").write_text(json.dumps(response, ensure_ascii=False, indent=2), encoding="utf-8")
            if response.get("ok") is not True:
                failure = response.get("error") or {}
                codes = [row.get("code") for row in (failure.get("detail") or {}).get("diagnostics", [])]
                raise ValueError("Native import rejected: " + str(failure.get("code")) + " " + str(codes))
            imported = data_of(response)
            (destination / "import.json").write_text(json.dumps(imported, ensure_ascii=False, indent=2), encoding="utf-8")
            receipts = imported.get("sources") or [{"sourceSha256": imported.get("sourceSha256")}]
            if (imported.get("ok") is not True or imported.get("started") is not False
                    or imported.get("contract") != request["contract"]
                    or [r.get("sourceSha256") for r in receipts] != [s["expectedSha256"] for s in sources]):
                raise ValueError("Native YAML import rejected or receipt changed; inspect import.json.")
            plan = json.loads(imported["authoredPlanJson"])
            if not flow_ci.same_identity(flow_ci.plan_identity(plan), expected):
                raise ValueError("Imported Cases/selections/inputs differ from the frozen manifest.")
            job = {"flowPlan": plan}
        # Execution and Reload must use the frozen plan after source fixtures disappear.
    remaining = deadline - time.monotonic()
    if remaining <= 0:
        raise ValueError("Smoke observation deadline expired during source preparation; no Start submitted.")
    result = await flow_ci.run(f"http://127.0.0.1:{port}/mcp", job, str(project),
                               destination, remaining, expected_identity=expected, resume=original)
    evidence = json.loads((destination / "ci-result.json").read_text(encoding="utf-8"))
    checks, error = [], evidence.get("error")
    state = {key: value for key, value in (evidence.get("state") or {}).items()
             if key in {"status", "phase", "runId", "elapsedMs", "businessOutcome", "cleanupOutcome",
                        "evidenceOutcome", "reportOutcome", "terminal", "unresolvedResources"}}
    if result == 0:
        try:
            checks = verify_prepare_reports(items, evidence, project)
        except ValueError as failure:
            result, error = 1, str(failure)
    return {"passed": result == 0, "expected": len(expected["selection"]), "operationId": evidence.get("operationId"),
            "journal": str(destination / "ci-result.json"), "state": state, "error": error,
            "prepareReportsVerified": checks}


async def run_flow(manifest, output, port, budget, resume_path=None):
    """Submit complete independent suites through CI, stopping at any unverified result.

    Resume observes only its original receipt and never continues the remaining sources.
    The CLI budget bounds this entire invocation, not each individual source anew.
    """
    items = manifest.get("flow", [])
    if not items:
        raise ValueError("Flow smoke requires complete YAML sources.")
    if resume_path:
        original = json.loads(resume_path.read_text(encoding="utf-8"))
        items = [item for item in items if flow_ci.same_identity(
            original.get("expectedIdentity"), expected_identity([item]))]
        if len(items) != 1:
            raise ValueError("Resume must match exactly one unchanged source in the manifest.")
    deadline = time.monotonic() + budget
    runs = []
    for index, item in enumerate(items):
        remaining = deadline - time.monotonic()
        if remaining <= 0:
            return {"passed": False, "runs": runs, "error": "Smoke observation deadline expired before next source."}
        destination = output / "flow" / f"{index:02d}"
        try:
            record = await _run_source({**manifest, "flow": [item]}, destination,
                                       port, remaining, resume_path)
        except Exception as error:
            record = {"passed": False, "expected": len(item["selection"]), "operationId": "",
                      "error": str(error) if isinstance(error, ValueError) else type(error).__name__,
                      "unconfirmed": True}
            journal = destination / "ci-result.json"
            if journal.exists():
                original = json.loads(journal.read_text(encoding="utf-8"))
                record.update(journal=str(journal), operationId=original.get("operationId", ""))
        record["module"] = item["module"]
        runs.append(record)
        (output / "flow-runs.json").write_text(json.dumps(runs, ensure_ascii=False, indent=2), encoding="utf-8")
        print(json.dumps({"module": item["module"], "operationId": record["operationId"],
                          "passed": record["passed"], "expected": record["expected"]}), flush=True)
        if not record["passed"]:
            break
    return {"passed": len(runs) == len(items) and all(run["passed"] for run in runs),
            "expected": sum(len(item["selection"]) for item in items), "runs": runs}
