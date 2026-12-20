"""Read Unity update journals through the public status service without dispatch."""
import asyncio
import json
from types import SimpleNamespace
from uuid import uuid4

import pytest

from upilot_mcp.domain.update_service import UpdateDomainService
from upilot_mcp.mcp_tools.status_tools import UPILOT_UPDATE_PROTOCOL_VERSION
from upilot_mcp.output_paths import UPDATE_STATE
from upilot_mcp.tool_registry import REGISTRY


def test_update_capability_matches_current_protocol():
    tool = REGISTRY.resolve("unity_upilot_update")
    assert UPILOT_UPDATE_PROTOCOL_VERSION == 2
    assert tool.capability_requirements == ("upilotUpdateProtocolVersion=2",)


@pytest.mark.parametrize("protocol,status,outcome,valid", [
    (2, "accepted", "None", True),
    (2, "running", "None", True),
    (2, "succeeded", "Succeeded", True),
    (1, "succeeded", "Succeeded", True),
    (1, "failed", "Failed", True),
    (1, "cancelled", "Cancelled", True),
    (1, "running", "None", False),
    (1, "accepted", "None", False),
    (True, "failed", "Failed", False),
    (2.0, "running", "None", False),
    (3, "succeeded", "Succeeded", False),
])
def test_update_status_protocol_compatibility(tmp_path, protocol, status, outcome, valid):
    identity = str(uuid4())
    record = {
        "schemaVersion": 1, "upilotUpdateProtocolVersion": protocol,
        "updateId": identity, "operationId": "op-original", "projectPath": str(tmp_path),
        "requestedVersion": "", "targetUpmVersion": "", "targetServerVersion": "",
        "targetGitCommit": "", "targetPythonLockSha256": "", "unityProcessId": 12,
        "unityProcessCreatedAt": 1, "oldServerProcessId": 11, "oldBridgeSessionId": "bridge",
        "acceptedAtUtcMs": 10, "deadlineAtUtcMs": 50, "phase": "Accepted",
        "status": status, "outcome": outcome, "errorCode": "", "error": "",
        "failurePhase": "", "nextAction": "", "stopOperationId": "",
        "startOperationId": "", "upmDispatchAttempted": False,
    }
    path = tmp_path / UPDATE_STATE / (identity + ".json")
    path.parent.mkdir(parents=True)
    original = json.dumps(record).encode()
    path.write_bytes(original)
    service = UpdateDomainService()
    service._status_project_root = lambda: tmp_path
    service.server = SimpleNamespace(expected_project_path=str(tmp_path),
                                     session_manager=SimpleNamespace(active=None),
                                     is_ready=lambda: False)
    result = asyncio.run(service.upilot_update_status(identity, str(tmp_path)))
    assert path.read_bytes() == original
    assert result.ok is valid
    if valid:
        assert result.data["operationId"] == "op-original"
        assert result.data["status"] == status
        expected = "current_process_unverified" if status in ("accepted", "running") else "historical_record"
        assert result.data["observationStatus"] == expected
    else:
        assert result.error.code == "UPILOT_UPDATE_JOURNAL_INVALID"


@pytest.mark.parametrize("pid,created,expected", [
    (12, 1, "current_process_verified"),
    (13, 1, "historical_unknown"),
    (12, 2, "historical_unknown"),
    (12, 0, "current_process_unverified"),
])
def test_active_update_after_reconnect(pid, created, expected):
    service = UpdateDomainService()
    session = SimpleNamespace(process_id=pid, process_created_at=created)
    service.server = SimpleNamespace(session_manager=SimpleNamespace(active=session),
                                     is_ready=lambda: True)
    record = {"status": "running", "unityProcessId": 12, "unityProcessCreatedAt": 1}
    observed = service._update_record_observation(record)
    assert observed["observationStatus"] == expected
    assert observed["status"] == "running"
    assert "observationStatus" not in record
    if created:
        assert observed["historicalOnly"] is (expected == "historical_unknown")
