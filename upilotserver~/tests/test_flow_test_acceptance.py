import asyncio
import copy
import importlib.util
import json
from pathlib import Path

import pytest

spec = importlib.util.spec_from_file_location(
    "flow_test_acceptance", Path(__file__).resolve().parents[1] / "scripts/flow_test_acceptance.py")
acceptance = importlib.util.module_from_spec(spec)
spec.loader.exec_module(acceptance)


def terminal(run="original", failed=0, **overrides):
    return dict(runGuid=run, terminal=True, status="completed", isRunning=False,
                resultAuthoritative=True, cleanupPending=False, cleanupSucceeded=True,
                cleanupResourcesReleased=True, unresolvedResources=[], runnerState="inactive",
                total=1, passed=1-failed, failed=failed, **overrides)


class Endpoint:
    def __init__(self):
        self.calls = []
        self.results = [terminal()]
        self.started = {"runGuid": "original"}
        self.now = 0
        self.journals = []
        self.start_error = None
        self.status = terminal("previous")

    async def call(self, name, args):
        self.calls.append((name, copy.deepcopy(args)))
        if name == "unity_ensure_ready":
            data = dict(ready=True, authoritative=True, isStale=False)
        elif name == "unity_test_status":
            data = self.status
        elif name == "unity_test_list":
            data = dict(selectionValid=True, matchedCount=1, unmatchedSelectors=[],
                        selectionDomain="domain", selectionSnapshotId="frozen", selectedTests=[{"fullName": "Fixture.Case"}])
        elif name == "unity_test_run":
            if self.start_error:
                raise self.start_error
            data = self.started
        else:
            data = self.results.pop(0) if len(self.results) > 1 else self.results[0]
            if isinstance(data, BaseException):
                raise data
        return {"ok": True, "data": data}

    async def pause(self, seconds):
        self.now += seconds

    async def run(self, **kwargs):
        return await acceptance.run_groups(self.call, [{"fixtures": ["Fixture"]}]*2,
                                          lambda value: self.journals.append(copy.deepcopy(value)),
                                          budget=3, clock=lambda: self.now, pause=self.pause, **kwargs)

    @property
    def starts(self):
        return [args for name, args in self.calls if name == "unity_test_run"]


@pytest.mark.parametrize("problem", ["timeout", "identity"])
def test_uncertain_run_never_submits_second_start(problem):
    if problem == "timeout":
        redaction_spec = importlib.util.spec_from_file_location(
            "p0_acceptance_redaction", Path(__file__).resolve().parents[1] / "scripts/p0_acceptance_call.py")
        redaction = importlib.util.module_from_spec(redaction_spec)
        redaction_spec.loader.exec_module(redaction)
        binding = {"output": {"nodeId": "preview", "scope": "currentCase", "path": "/confirmToken"}}
        schema = {"type": "string", "minLength": 1, "maxLength": 128, "default": ""}
        nested = {"bindings": {"confirmToken": binding}, "properties": {"confirmToken": schema},
                  "token": "private-token-123", "echo": "private-token-123", "safe": "currentCase string"}
        raw = {"payloadJson": json.dumps(nested), "password": "private-password-456",
               "echo": "private-token-123 private-password-456"}
        before = copy.deepcopy(raw)
        safe = redaction._redact(raw)
        decoded = json.loads(safe["payloadJson"])
        assert decoded["bindings"]["confirmToken"] == binding
        assert decoded["properties"]["confirmToken"] == schema
        assert decoded["safe"] == "currentCase string"
        assert "private-token-123" not in str(safe) and "private-password-456" not in str(safe)
        assert decoded["token"] == "[REDACTED]" and raw == before
        assert redaction._redact({"token": {"type": {"value": "private-token-123"}}}) == {"token": "[REDACTED]"}
        assert redaction._redact({"token": {"type": "string", "default": "private-token-123"}}) == {"token": "[REDACTED]"}
        with pytest.raises(redaction.CallPreflightError):
            redaction._validate_call("unity_reflection_call", {"confirmToken": "private-token-123"})
    endpoint = Endpoint()
    if problem == "timeout":
        endpoint.results = [{"runGuid": "original", "status": "running"}]
    elif problem == "parse":
        endpoint.results = ["malformed"]
    elif problem == "missing_guid":
        endpoint.started = {}
    elif problem == "pending_cleanup":
        pending = terminal()
        pending.update(cleanupPending=True, cleanupSucceeded=False)
        endpoint.results = [pending]
    elif problem == "identity":
        endpoint.results = [terminal("other")]
    else:
        endpoint.start_error = TimeoutError()
    journal = asyncio.run(endpoint.run())
    assert journal["state"] == "unconfirmed"
    assert len(endpoint.starts) == 1
    dispatched = next(row for row in endpoint.journals if row["state"] == "sent_unknown")
    assert dispatched["runs"][0]["sendState"] == "sent_unknown"
    assert endpoint.starts[0]["expectedSelectionSnapshotId"] == "frozen"
