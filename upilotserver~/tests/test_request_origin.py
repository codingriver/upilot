"""D19: namespaced MCP labels are diagnostic, frozen and never authorization.

These tests exercise the registered unified call entry and existing task/queue
projections. They do not start Unity, services, or generic Operation/Step work.
"""
import asyncio
import copy
from types import SimpleNamespace

import pytest
from mcp.server.fastmcp import Context
from mcp.shared.context import RequestContext
from mcp.types import CallToolRequest, CallToolResult

from upilot_mcp import mcp_stdio_server as runtime
from upilot_mcp.domain import queue_service
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.operation_context import (
    ORIGIN_META_KEY, REQUEST_ORIGIN, normalize_request_origin, request_origin_from_context,
)
from upilot_mcp.responses import ok


def context_for(origin=None, *, include_meta=True):
    params = {"name": "unity_task_start", "arguments": {
        "taskName": "owned fixture", "toolName": "fixture.work"}}
    if include_meta:
        params["_meta"] = {ORIGIN_META_KEY: origin}
    request = CallToolRequest.model_validate({"method": "tools/call", "params": params})
    ctx = Context(request_context=RequestContext(
        request_id="owned-request", meta=request.params.meta,
        session=None, lifespan_context=None,
    ))
    return request, ctx


@pytest.mark.parametrize("tool_names", [("unity_task_start", "unity_task_start")])
def test_registered_mcp_entry_isolates_concurrent_chat_metadata(monkeypatch, tool_names):
    async def scenario():
        outer = REQUEST_ORIGIN.set({"clientId": "outer", "chatId": "outer"})
        try:
            entered = 0
            both = asyncio.Event()
            async def fake_call(name, arguments, context=None, convert_result=False):
                nonlocal entered
                before = normalize_request_origin(REQUEST_ORIGIN.get())
                entered += 1
                if entered == 2:
                    both.set()
                await asyncio.wait_for(both.wait(), 2)
                assert normalize_request_origin(REQUEST_ORIGIN.get()) == before
                assert "requestOrigin" not in arguments and "_meta" not in arguments
                return CallToolResult(content=[], structuredContent={"requestOrigin": before})
            monkeypatch.setattr(runtime, "_original_tool_manager_call_tool", fake_call)
            monkeypatch.setattr(runtime, "_write_mcp_tool_call_log", lambda *a, **k: None)
            async def call(index):
                request, ctx = context_for({"clientId": "client", "chatId": f"chat-{index}"})
                arguments = request.params.arguments if tool_names[index] == "unity_task_start" else {"taskId": "owned"}
                return await runtime.mcp._tool_manager.call_tool(tool_names[index], arguments, context=ctx)
            results = await asyncio.gather(call(0), call(1))
            assert [r.structuredContent["requestOrigin"]["chatId"] for r in results] == ["chat-0", "chat-1"]
            assert REQUEST_ORIGIN.get() == {"clientId": "outer", "chatId": "outer"}
        finally:
            REQUEST_ORIGIN.reset(outer)
    asyncio.run(scenario())
