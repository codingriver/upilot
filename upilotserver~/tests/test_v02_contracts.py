from __future__ import annotations

import asyncio
import os
import ast
import base64
import hashlib
import json
import subprocess
import sys
import types
from pathlib import Path

import pytest

from upilot_mcp.config import diagnose_client_configs
from upilot_mcp.dispatcher import CommandDispatcher
from upilot_mcp.models import ToolResponse
from upilot_mcp.domain.task_service import TaskDomainService
from upilot_mcp.domain.status_service import StatusDomainService
from upilot_mcp.responses import fail, ok
from upilot_mcp.state_store import StateStore
from upilot_mcp.tool_registry import REGISTRY, ToolDescriptor, ToolRegistry, dispatch_public_tool, register_public_tool
from upilot_mcp.config import CONFIG


class _Transport:
    def __init__(self, result: dict) -> None:
        self.result = result
        self.future: asyncio.Future | None = None

    def is_ready(self) -> bool:
        return True

    def register_pending(self, command_id: str) -> asyncio.Future:
        self.future = asyncio.get_running_loop().create_future()
        return self.future

    async def send_command(self, command_id: str, name: str, payload: dict) -> None:
        assert self.future is not None
        self.future.set_result(self.result)

    def unregister_pending(self, command_id: str) -> None:
        self.unregistered = getattr(self, "unregistered", [])
        self.unregistered.append(command_id)


def test_registry_is_stable_and_reports_flow_availability() -> None:
    registry = ToolRegistry()
    registry.register(ToolDescriptor("unity_z", "z", "test"))
    registry.register(ToolDescriptor("unity_a", "a", "test", feature="flow"))

    assert [item.name for item in registry.list()] == ["unity_a", "unity_z"]
    available = registry.find(availability="available")
    assert [item["name"] for item in available] == ["unity_a", "unity_z"]
    assert all(item["registered"] for item in available)

    from upilot_mcp import mcp_stdio_server as runtime
    names = {item.name for item in asyncio.run(runtime.mcp.list_tools())}
    removed = {
        "unity_compile_errors_get", "unity_test_force_reset", "unity_agent_rules_check",
        "unity_agent_rules_install", "unity_editor_e2e_run", "unity_upilot_flow_migrate",
        "unity_upilot_flow_force_reset",
        "unity_auto_fix_start", "unity_auto_fix_stop", "unity_auto_fix_status",
    }
    canonical = {
        "unity_compile_errors", "unity_test_force_cleanup", "unity_agent_integrations_check",
        "unity_agent_integrations_sync", "unity_flow_yaml_import", "unity_operation_validate",
        "unity_operation_start",
    }
    assert not names.intersection(removed)
    assert not any(name.startswith("unity_upilot_flow_") for name in names)
    assert "unity_flow_control" in names
    assert canonical <= names
    assert not any(REGISTRY.resolve(name) for name in removed)
    assert not hasattr(CONFIG, "flow_enabled")


def test_explicit_patch_preserves_other_code_and_rejects_ambiguous_matches(tmp_path) -> None:
    from upilot_mcp import PatchApplyService, PatchRequest

    writer = PatchApplyService(str(tmp_path))
    path = tmp_path / "Example.cs"
    source = "class Example {\n    int value = 1\n    void Run() { MissingMethod(); }\n}\n"
    path.write_bytes(source.encode("utf-8"))
    result = writer.apply_patch(PatchRequest("explicit", path.name, "replace_block", "int value = 1", "int value = 1;"))
    assert result["writeStatus"] == "success"
    assert path.read_text(encoding="utf-8") == source.replace("int value = 1", "int value = 1;")
    before = path.read_bytes()
    for old in ("absent text", " "):
        result = writer.apply_patch(PatchRequest("invalid", path.name, "replace_block", old, "replacement"))
        assert result["writeStatus"] == "failed"
        assert path.read_bytes() == before


def test_registry_find_supports_multi_token_queries_and_runtime_availability() -> None:
    registry = ToolRegistry()
    registry.register(ToolDescriptor("unity_sync_after_disk_write", "sync_after_disk_write", "resource"))
    registry.register(ToolDescriptor("unity_compile_errors", "compile_errors", "compile"))
    registry.register(
        ToolDescriptor(
            "unity_asset_modify_data",
            "asset_modify_data",
            "asset",
            destructive=True,
            requires_write_access=True,
        )
    )

    sync_matches = registry.find(
        query="sync disk write",
        connected=False,
        server_ready=False,
        write_access_approved=False,
    )
    assert sync_matches[0]["name"] == "unity_sync_after_disk_write"
    assert sync_matches[0]["registered"] is True
    assert sync_matches[0]["callableNow"] is False
    assert sync_matches[0]["unavailableReason"] == "UNITY_NOT_CONNECTED"

    write_matches = registry.find(
        query="modify data",
        connected=True,
        server_ready=True,
        write_access_approved=False,
    )
    assert write_matches[0]["name"] == "unity_asset_modify_data"
    assert write_matches[0]["requiresWriteAccess"] is True
    assert write_matches[0]["callableNow"] is False
    assert write_matches[0]["unavailableReason"] == "WRITE_ACCESS_NOT_APPROVED"

    exact = registry.find(
        query="unity_compile_errors",
        availability="callableNow",
        connected=True,
        server_ready=True,
        write_access_approved=True,
    )
    assert exact[0]["name"] == "unity_compile_errors"
    assert exact[0]["exactMatch"] is True


def test_dispatcher_preserves_authoritative_bridge_context(tmp_path) -> None:
    context = {
        "connected": True,
        "authoritative": True,
        "source": "bridge-response",
        "sessionId": "session-1",
        "updatedAt": 123,
        "playModeState": "play",
        "isCompiling": False,
        "activeScene": "World",
        "lastMainThreadPumpAt": 123,
        "mainThreadQueueDepth": 2,
        "processId": 42,
    }
    state = StateStore()
    state.configure_project(str(tmp_path))
    dispatcher = CommandDispatcher(_Transport({"type": "result", "payload": {"ok": True}, "context": context}), state)
    result = asyncio.run(dispatcher.call("req-context", "test.command", {}))

    assert result.ok
    assert result.context == context
    # Unordered command context is evidence on the response, never a state producer.
    assert state.editor.play_mode_state == "unknown"
    assert state.editor.authoritative is False
    assert not state.producer_epoch
    from test_unity_status import native_snapshot
    ordered = native_snapshot("PlayModeIdle")
    ordered.update(sessionId="session-1", snapshotId="session-1:1", playModeState="play", processId=42, mainThreadQueueDepth=2)
    ordered["uStatusSnapshot"]["processId"] = 42
    assert state.update_editor_execution_state(ordered)
    received_at = state.received_at
    assert state.verify_editor_context({**context, "snapshotId": state.snapshot_id})
    assert state.editor.play_mode_state == "play" and state.editor.process_id == 42
    assert state.received_at == received_at, "A query cannot refresh authoritative facts."


def test_public_fields_and_proxy_require_exact_schema_names():
    from upilot_mcp.tool_registry import normalize_public_mcp_arguments, _normalize_proxy_arguments
    schema = {"properties": {"runId": {"type": "string"}}}
    assert normalize_public_mcp_arguments("tool", {"runId": "r"}, schema) == ({"runId": "r"}, None)
    for name in ("run_id", "RunId", "RUNID"):
        _, error = normalize_public_mcp_arguments("tool", {name: "r"}, schema)
        assert error["unknownArguments"] == [name] and error["sideEffectsMayHaveOccurred"] is False
    def method(run_id): return run_id
    assert _normalize_proxy_arguments(method, {"run_id": "r"}) == ({"run_id": "r"}, None)
    assert _normalize_proxy_arguments(method, {"runId": "r"})[1]["unknownArguments"] == ["runId"]
    import inspect
    from upilot_mcp.tool_facade import McpToolFacade
    from upilot_mcp.tool_registry import _PUBLIC_TOOL_HANDLERS, _public_proxy_argument_schema
    from upilot_mcp import mcp_stdio_server  # register the actual public handlers
    for name, handler in _PUBLIC_TOOL_HANDLERS.items():
        descriptor = REGISTRY.resolve(name)
        facade = getattr(McpToolFacade, descriptor.facade_method, None) if descriptor else None
        if facade is None:
            continue
        fields = _public_proxy_argument_schema(facade, handler)
        assert {entry["name"] for entry in fields} == set(inspect.signature(handler).parameters), name
        if "excludeUPilot" in {entry["name"] for entry in fields}:
            _, error = _normalize_proxy_arguments(facade, {"exclude_upilot": True}, name)
            assert error["unknownArguments"] == ["exclude_upilot"]
