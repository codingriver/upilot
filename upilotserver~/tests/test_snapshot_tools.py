from __future__ import annotations

import asyncio
import hashlib
from types import SimpleNamespace

import pytest
from PIL import Image
from mcp.server.fastmcp.exceptions import ToolError

from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.domain.snapshot_service import SnapshotDomainService
from upilot_mcp.mcp_tools import snapshot_tools
from upilot_mcp.responses import ok
from upilot_mcp.tool_registry import REGISTRY, dispatch_public_tool


class _Dispatcher:
    def __init__(self, responses):
        self.responses = list(responses)
        self.calls: list[tuple[str, dict]] = []

    async def call(self, request_id: str, name: str, payload: dict):
        self.calls.append((name, payload))
        if not self.responses:
            raise AssertionError(f"Unexpected dispatcher call: {name}")
        return self.responses.pop(0)


def _service(*responses):
    service = SnapshotDomainService()
    service.dispatcher = _Dispatcher(responses)
    return service


def test_snapshot_capture_applies_strict_defaults_and_polls_to_terminal() -> None:
    service = _service(
        ok("start", {"snapshotId": "snapshot-1", "status": "queued", "terminal": False}),
        ok("status", {"snapshotId": "snapshot-1", "status": "completed", "terminal": True}),
    )

    result = asyncio.run(
        service.snapshot_capture(
            [{"targetId": "main", "kind": "camera", "exactName": "Main Camera"}],
            wait_ms=100,
        )
    )

    assert result.ok is True
    assert result.data["status"] == "completed"
    assert [call[0] for call in service.dispatcher.calls] == [
        "snapshot.start",
        "snapshot.status",
    ]
    start_payload = service.dispatcher.calls[0][1]
    assert start_payload["channels"] == ["color"]
    assert start_payload["syncMode"] == "sameFrame"
    assert start_payload["completionPolicy"] == "allOrNothing"
    assert start_payload["capturePolicy"] == {
        "requireVerifiedPixels": True,
        "allowFallback": False,
        "allowOcclusionSensitive": False,
        "allowStaleFrame": False,
        "maxStaleFrameAgeMs": 0,
    }
