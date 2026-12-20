"""Select and observe native Unity tests; never execute Flow callbacks or replay starts.

Selections are a JSON array of exact unity_test_list argument objects. Each call uses
the repository evidence client (including its exact project/permission checks). A
durable journal is written before dispatch. --resume observes an existing run only;
it never continues the queue or submits a new run.
"""
import argparse
import asyncio
from contextlib import contextmanager, ExitStack, redirect_stdout
import importlib.util
import io
import json
from pathlib import Path
import time
import uuid


spec = importlib.util.spec_from_file_location(
    "flow_acceptance_evidence", Path(__file__).with_name("p0_acceptance_call.py"))
evidence = importlib.util.module_from_spec(spec)
spec.loader.exec_module(evidence)

TERMINALS = {"completed", "failed", "aborted", "no_tests"}
SELECTOR_KEYS = {"testMode", "testNames", "fixtures", "assemblies", "categories", "matchMode"}


class ObservationStopped(RuntimeError):
    """A fixed diagnostic; the native run may still be executing."""


def data_of(response):
    if not isinstance(response, dict) or response.get("ok") is not True or not isinstance(response.get("data"), dict):
        raise ObservationStopped("Tool result is unavailable or malformed; no further run will be submitted.")
    return response["data"]


def cleaned(data):
    return (data.get("terminal") is True and data.get("status") in TERMINALS
            and data.get("isRunning") is False and data.get("resultAuthoritative") is True
            and data.get("cleanupPending") is False and data.get("cleanupSucceeded") is True
            and data.get("cleanupResourcesReleased") is True and data.get("unresolvedResources") == []
            and data.get("runnerState") == "inactive" and not data.get("persistenceError"))


def passed(data):
    return (cleaned(data) and data.get("status") == "completed" and data.get("failed") == 0
            and isinstance(data.get("total"), int) and data["total"] > 0
            and data.get("passed") == data["total"])


async def native_slot_available(call, status):
    if cleaned(status):
        return True
    if (status.get("status") == "idle" and status.get("isRunning") is False
            and status.get("runnerState") == "inactive" and status.get("cleanupPending") is False
            and status.get("unresolvedResources") == [] and not status.get("persistenceError")):
        return True
    # After an explicit service restart, UTF has no current UPilot record. Its
    # default runnerState is unknown, not an occupancy observation. Never apply
    # this branch to an old run, uncertain dispatch or outstanding cleanup.
    if not (status.get("status") == "none" and status.get("isRunning") is False
            and status.get("runnerStartAttempted") is False and not status.get("runGuid")
            and not status.get("runAdmissionId") and not status.get("operationId")
            and not status.get("originatingRequestId") and not status.get("persistenceError")
            and status.get("cleanupPending") is False and status.get("unresolvedResources") == []):
        return False
    # test.status currently has no observation for the empty slot. Use the same
    # read-only official UTF API as native admission, through public reflection.
    # Do not create an API instance, restore work or dispatch any test here.
    probe = data_of(await call("unity_reflection_call", {
        "type_name": "UnityEditor.TestTools.TestRunner.Api.TestRunnerApi",
        "method_name": "IsRunActive"}))
    value = probe.get("resultValue", {})
    return (value.get("kind") == "literal" and value.get("typeName") == "System.Boolean"
            and value.get("valueJson") == "false")


def selection_args(value):
    if not isinstance(value, dict) or set(value) - SELECTOR_KEYS:
        raise ValueError("Use exact selection fields; filters and run options are not accepted.")
    if value.get("testMode", "EditMode") not in {"EditMode", "PlayMode"}:
        raise ValueError("testMode must be EditMode or PlayMode.")
    if not any(value.get(key) for key in ("testNames", "fixtures", "assemblies", "categories")):
        raise ValueError("An explicit nonempty selection is required.")
    for key in ("testNames", "fixtures", "assemblies", "categories"):
        if key in value and (not isinstance(value[key], list) or not value[key]
                             or any(not isinstance(item, str) or not item.strip() for item in value[key])):
            raise ValueError("Selectors must be nonempty lists of nonempty strings.")
    return {"testMode": "EditMode", **value, "requireAllSelectorsMatch": True}


async def observe(call, run_guid, deadline, *, clock=time.monotonic, pause=asyncio.sleep, interval=2):
    while clock() < deadline:
        # Only this original run is observed, also after a reconnect.
        async with asyncio.timeout(max(0.001, deadline - clock())):
            data = data_of(await call("unity_test_results", {"runGuid": run_guid, "detailLevel": "full", "count": 1000}))
        if data.get("runGuid") != run_guid:
            raise ObservationStopped("Run identity mismatch; original run remains unconfirmed.")
        if cleaned(data):
            return data
        if data.get("terminal") is True and data.get("cleanupPending") is False:
            raise ObservationStopped("Terminal result lacks verified resource disposition.")
        await pause(min(interval, max(0, deadline - clock())))
    raise ObservationStopped("Observation deadline expired; native termination is unconfirmed.")


async def run_groups(call, groups, save, *, budget=600, continue_after_failure=False,
                     clock=time.monotonic, pause=asyncio.sleep):
    groups = [selection_args(group) for group in groups]
    if not groups:
        raise ValueError("At least one selection is required.")
    journal = {"schemaVersion": 1, "groups": groups, "continueAfterFailure": continue_after_failure,
               "observationBudgetSeconds": budget, "runs": [], "state": "preflight"}
    save(journal)
    try:
        for group in groups:
            ready = data_of(await call("unity_ensure_ready", {"requiredEditorMode": "edit", "editorModeControl": "manual"}))
            # Server implementations may put the authoritative snapshot under executionState.
            ready = ready.get("executionState", ready)
            if not (ready.get("ready") is True and ready.get("authoritative") is True and ready.get("isStale") is False):
                raise ObservationStopped("Fresh authoritative Editor readiness is required.")
            status = data_of(await call("unity_test_status", {"detailLevel": "full"}))
            if not await native_slot_available(call, status):
                raise ObservationStopped("Existing native activity or resource disposition is unknown.")
            selected = data_of(await call("unity_test_list", group))
            if not (selected.get("selectionValid") is True and selected.get("matchedCount", 0) > 0
                    and selected.get("selectionDomain") and selected.get("selectionSnapshotId")
                    and not selected.get("unmatchedSelectors")):
                raise ObservationStopped("Selection did not discover every expected selector.")
            args = {**group, "expectedSelectionDomain": selected["selectionDomain"],
                    "expectedSelectionSnapshotId": selected["selectionSnapshotId"]}
            deadline = clock() + budget
            record = {"requestId": "acceptance-" + uuid.uuid4().hex, "arguments": args,
                      "selectedTests": selected.get("selectedTests", []), "sendState": "sent_unknown",
                      "observationStartedAtUtcMs": int(time.time() * 1000)}
            journal["runs"].append(record)
            journal["state"] = "sent_unknown"
            save(journal)  # Durable before entering the non-idempotent call.
            async with asyncio.timeout(max(0.001, deadline - clock())):
                started = data_of(await call("unity_test_run", args))
            if not isinstance(started.get("runGuid"), str) or not started["runGuid"]:
                raise ObservationStopped("Dispatch receipt has no runGuid; do not replay start.")
            record.update(sendState="response_received", runGuid=started["runGuid"])
            journal["state"] = "observing"
            save(journal)
            result = await observe(call, record["runGuid"], deadline, clock=clock, pause=pause)
            record["result"] = result
            record["passed"] = passed(result)
            journal["state"] = "terminal_clean"
            save(journal)
            if not record["passed"] and not continue_after_failure:
                break
        journal["state"] = "passed" if len(journal["runs"]) == len(groups) and all(r.get("passed") for r in journal["runs"]) else "failed"
    except (Exception, asyncio.CancelledError) as exc:
        journal["state"] = "unconfirmed"
        journal["stopReason"] = str(exc) if isinstance(exc, ObservationStopped) else type(exc).__name__
    save(journal)
    return journal


class EvidenceCalls:
    def __init__(self, project, port, prefix):
        self.project, self.port, self.prefix = project, port, prefix

    async def __call__(self, tool, args):
        out = io.StringIO()
        with redirect_stdout(out):
            await evidence.main(["--project", self.project, "--port", str(self.port), "--tool", tool,
                                 "--args", json.dumps(args), "--output", f"{self.prefix}-{uuid.uuid4().hex}.json"])
        report = json.loads(out.getvalue())
        if report.get("transport", {}).get("sendState") != "response_received":
            raise ObservationStopped("Transport did not return a receipt; inspect immutable call evidence.")
        observation = json.loads(Path(report["path"]).read_text(encoding="utf-8"))
        return observation.get("result")


@contextmanager
def endpoint_lock(path):
    """Cover an existing pre-upgrade lock while all launchers switch to the new root."""
    from upilot_mcp.output_paths import ACCEPTANCE_LOCKS, LEGACY_STATE
    with ExitStack() as locks:
        if path.parent.parts[-len(ACCEPTANCE_LOCKS.parts):] == ACCEPTANCE_LOCKS.parts:
            project = path.parents[len(ACCEPTANCE_LOCKS.parts)]
            legacy = project / LEGACY_STATE / "AcceptanceLocks" / path.name
            if legacy.is_file():
                locks.enter_context(_lock_file(legacy))
        locks.enter_context(_lock_file(path))
        yield


@contextmanager
def _lock_file(path):
    """Process-owned OS lock; an abandoned file does not imply a live owner."""
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("a+b") as handle:
        handle.seek(0)
        if not handle.read(1):
            handle.write(b"0")
            handle.flush()
        handle.seek(0)
        if __import__("os").name == "nt":
            import msvcrt
            msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        try:
            yield
        finally:
            handle.seek(0)
            if __import__("os").name == "nt":
                msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
            else:
                fcntl.flock(handle.fileno(), fcntl.LOCK_UN)


async def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--project", choices=["UPilotTest", "UPilotTest2022"], default="UPilotTest")
    parser.add_argument("--port", type=int, default=8011)
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--selection-file", type=Path)
    source.add_argument("--resume", type=Path, help="Observe only the journal's original run; never dispatch.")
    parser.add_argument("--budget", type=float, default=600)
    parser.add_argument("--continue-after-failure", action="store_true")
    args = parser.parse_args(argv)
    if not 0 < args.budget <= 3600:
        parser.error("budget must be greater than zero and at most 3600 seconds")
    project = Path(__file__).resolve().parents[2] / "Tests~" / args.project
    from upilot_mcp.output_paths import ACCEPTANCE_OBSERVATIONS, ACCEPTANCE_LOCKS, output_path
    directory = output_path(project.resolve(), ACCEPTANCE_OBSERVATIONS)
    directory.mkdir(parents=True, exist_ok=True)
    prefix = "flow-acceptance-" + uuid.uuid4().hex
    output = directory / (prefix + ".json")
    latest = None

    def save(journal):
        nonlocal latest
        # Every revision is immutable. A failed write blocks the next dispatch.
        latest, _, _ = evidence._write_observation(output, {**journal, "observationId": uuid.uuid4().hex,
                                                          "project": str(project), "port": args.port})

    with endpoint_lock(output_path(project.resolve(), ACCEPTANCE_LOCKS) / f"flow-acceptance-{args.port}.lock"):
        call = EvidenceCalls(args.project, args.port, prefix)
        if args.resume:
            original = json.loads(args.resume.read_text(encoding="utf-8"))
            if Path(original["project"]).resolve() != project.resolve() or original["port"] != args.port:
                raise ValueError("Resume project/endpoint must match the original journal.")
            record = original["runs"][-1]
            if not record.get("runGuid"):
                raise ObservationStopped("Original dispatch has no runGuid; manual read-only correlation is required.")
            # Explicit resume has its own observation budget, never a native execution deadline.
            try:
                result = await observe(call, record["runGuid"], time.monotonic() + args.budget)
                journal = {"resumedFrom": str(args.resume), "runGuid": record["runGuid"],
                           "result": result, "state": "passed" if passed(result) else "failed"}
            except (Exception, asyncio.CancelledError) as exc:
                journal = {"resumedFrom": str(args.resume), "runGuid": record["runGuid"],
                           "state": "unconfirmed", "stopReason": type(exc).__name__}
            save(journal)
        else:
            groups = json.loads(args.selection_file.read_text(encoding="utf-8"))
            journal = await run_groups(call, groups, save, budget=args.budget,
                                       continue_after_failure=args.continue_after_failure)
    print(json.dumps({"state": journal["state"], "journal": str(latest),
                      "runGuids": [r.get("runGuid") for r in journal.get("runs", [])]}, ensure_ascii=False))
    return 0 if journal["state"] == "passed" else 1


if __name__ == "__main__":
    raise SystemExit(asyncio.run(main()))
