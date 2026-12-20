from __future__ import annotations

import asyncio

import pytest

from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.config import CONFIG
from upilot_mcp.domain.resource_service import ResourceDomainService, _require_mutation_success
from upilot_mcp.mcp_tools import resource_tools
from upilot_mcp.responses import fail, ok
from upilot_mcp.tool_registry import REGISTRY, dispatch_public_tool, proxy_argument_schema


PAIR = {"sourcePath": "Assets/Source.asset", "destinationPath": "Assets/Target.asset"}


class RecordingDispatcher:
    def __init__(self, receipt=None):
        self.calls = []
        self.receipt = receipt if receipt is not None else {"ok": True, "verified": True}

    async def call(self, request_id, command, payload):
        self.calls.append((command, payload))
        return ok(request_id, self.receipt, context={"fixture": True}, timing={"totalMs": 1})


@pytest.fixture
def service(monkeypatch):
    monkeypatch.setattr(CONFIG, "write_access_approved", True)
    monkeypatch.setattr("upilot_mcp.tool_registry.refresh_config_if_changed", lambda: None)
    facade = ResourceDomainService()
    facade.dispatcher = RecordingDispatcher()
    monkeypatch.setattr(resource_tools, "_get_facade", lambda: facade)
    return facade


@pytest.mark.parametrize("operation", ["copy"])
@pytest.mark.parametrize("arguments,payload", [(PAIR, PAIR)])
def test_native_and_proxy_transfer_forward_identical_payload_once(service, operation, arguments, payload):
    name = "unity_asset_" + operation
    native = asyncio.run(runtime.mcp._tool_manager.call_tool(name, arguments))
    proxy = asyncio.run(dispatch_public_tool(service, name, arguments))
    assert native.structuredContent["ok"] is True
    assert proxy.ok is True
    assert service.dispatcher.calls == [("asset." + operation, payload)] * 2
