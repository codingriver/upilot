from __future__ import annotations

import asyncio
import json
from dataclasses import replace
from types import SimpleNamespace

from test_bridge_frame_boundaries import loopback, receive, wire
from upilot_mcp.mcp_stdio_server import mcp
from upilot_mcp.tool_inventory import PAGE_SIZE, ToolInventoryExporter
from upilot_mcp.tool_registry import REGISTRY, ToolDescriptor


def test_inventory_matches_formal_public_tools_and_does_not_mutate_schemas():
    def official():
        return {tool.name: (tool.description, json.dumps(tool.parameters, sort_keys=True))
                for tool in mcp._tool_manager.list_tools()}

    before = official()
    exporter = ToolInventoryExporter(mcp._tool_manager.list_tools, REGISTRY.list)
    page = exporter.read_page({"version": 1, "offset": 0})
    revision = page["revision"]
    rows = list(page["tools"])
    while page["nextOffset"] != -1:
        page = exporter.read_page({"version": 1, "offset": page["nextOffset"], "revision": revision})
        assert page["revision"] == revision
        assert len(page["tools"]) <= PAGE_SIZE
        rows.extend(page["tools"])
    assert len(rows) > 200
    assert [item["name"] for item in rows] == sorted(before)
    assert official() == before
    assert all("inputSchema" not in row and "parameters" not in row for row in rows)
    python_tool = next(row for row in rows if row["name"] == "unity_script_analyze")
    assert python_tool["executionBackend"] == "server"
    assert python_tool["moduleId"] == "analysis"
    assert python_tool["requiresUnityConnection"]
    assert python_tool["displayName"] == "分析 C# 脚本"
    assert exporter.read_page({"version": 1, "offset": 0, "revision": revision})["unchanged"]


def test_inventory_reports_missing_descriptors_and_rejects_an_outdated_page():
    tools = [SimpleNamespace(name=f"tool_{i:03}", title=None, description="功能") for i in range(135)]
    names = [ToolDescriptor("tool_000", "call", "test"), ToolDescriptor("unregistered", "call", "test")]
    exporter = ToolInventoryExporter(lambda: tools, lambda: names)
    first = exporter.read_page({"version": 1, "offset": 0})
    assert first["unregisteredDescriptorCount"] == 1
    unknown = first["tools"][1]
    assert unknown["name"] == "tool_001" and not unknown["descriptorKnown"]
    assert unknown["executionBackend"] == "unknown"
    names[0] = replace(names[0], requires_unity_connection=False)
    second = exporter.read_page({"version": 1, "offset": 0})
    assert second["revision"] != first["revision"]
    assert exporter.read_page({"version": 1, "offset": first["nextOffset"], "revision": first["revision"]}) == {
        "error": "revision_changed",
    }
    assert exporter.read_page({"version": 2, "offset": 0}) == {"error": "unsupported"}


def test_production_bridge_routes_inventory_only_on_the_authenticated_ready_session(tmp_path):
    async def exercise():
        async with loopback(tmp_path) as (server, connect, _):
            server._tool_inventory = ToolInventoryExporter(mcp._tool_manager.list_tools, REGISTRY.list)
            peer = await connect("module-view-test")
            request = {"version": 1, "offset": 0}
            await peer.send(wire("old-session", "event", "module_view.get", request, "old-id"))
            await peer.send(wire("module-view-test", "command", "module_view.get", request, "wrong-type"))
            await peer.send(wire("module-view-test", "event", "module_view.get", request, "current-id"))
            reply = await receive(peer)
            assert reply["name"] == "module_view.snapshot" and reply["id"] == "current-id"
            assert reply["sessionId"] == "module-view-test"
            assert reply["payload"]["projectPath"] == str(tmp_path)
            assert reply["payload"]["serverLifecycleId"] == server._connection.lifecycle_id
            assert reply["payload"]["total"] == len(mcp._tool_manager.list_tools())
            assert not server.state.commands and not server._pending

    asyncio.run(exercise())
