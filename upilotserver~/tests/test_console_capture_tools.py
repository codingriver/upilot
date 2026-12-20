from __future__ import annotations

import asyncio
import json
from types import SimpleNamespace
from unittest.mock import AsyncMock

from upilot_mcp.domain.status_service import StatusDomainService
from upilot_mcp.responses import fail, ok
from upilot_mcp.tool_registry import REGISTRY


def test_console_capture_public_tools_are_registered_with_safety_metadata() -> None:
    from upilot_mcp.mcp_tools import status_tools  # noqa: F401

    expected = {
        "unity_console_capture_start",
        "unity_console_capture_status",
        "unity_console_capture_read",
        "unity_console_capture_stop",
        "unity_console_capture_attach",
        "unity_console_capture_detach",
        "unity_console_capture_list",
        "unity_console_capture_cleanup",
    }
    assert expected.issubset({item.name for item in REGISTRY.list()})

    start = REGISTRY.resolve("unity_console_capture_start")
    stop = REGISTRY.resolve("unity_console_capture_stop")
    cleanup = REGISTRY.resolve("unity_console_capture_cleanup")
    assert start is not None and start.idempotent is False and start.destructive is False
    assert stop is not None and stop.idempotent is False and stop.destructive is True
    assert cleanup is not None and cleanup.idempotent is False and cleanup.destructive is True


def test_attachment_retention_uses_frozen_completion_and_cleanup_keeps_unknown_readers(tmp_path):
    from upilot_mcp.output_paths import CONSOLE_CAPTURES, EXPIRABLE_ROOTS
    from upilot_mcp.output_retention import sweep_outputs, protected_output_paths
    from datetime import datetime, timedelta

    async def check():
        source = tmp_path / CONSOLE_CAPTURES / "source"
        source.mkdir(parents=True)
        now = datetime.now().astimezone()
        old = int((now - timedelta(days=10)).timestamp() * 1000)
        completed = int(now.timestamp() * 1000)
        attachment = dict(attachmentId="reader", sourceDirectory=str(source), detachedAt=old)
        assert await StatusDomainService._retain_attachment_output(str(tmp_path), attachment)
        assert source in protected_output_paths(tmp_path)
        assert sweep_outputs(tmp_path, allowed_roots=EXPIRABLE_ROOTS)["deleted"] == 0
        attachment.update(detached=True, export=dict(complete=True, completedAt=completed))
        assert await StatusDomainService._retain_attachment_output(str(tmp_path), attachment, complete=True)
        assert source in protected_output_paths(tmp_path, now=now + timedelta(days=2))
        assert source not in protected_output_paths(tmp_path, now=now + timedelta(days=3))
        # Enrollment retries never replace the persisted completion time with query time.
        assert await StatusDomainService._retain_attachment_output(str(tmp_path), attachment, complete=True)
        assert source not in protected_output_paths(tmp_path, now=now + timedelta(days=3))
        service = StatusDomainService()
        service.server = SimpleNamespace(state=SimpleNamespace(_project_path=str(tmp_path),
            load_capture_attachments=lambda: [dict(sourceDirectory=str(source), detached=False)]))
        service.dispatcher = SimpleNamespace(call=AsyncMock(return_value=ok("req", {})))
        response = await service.console_capture_cleanup()
        assert response.ok
        payload = service.dispatcher.call.call_args.args[2]
        assert str(source) in payload["protectedDirectories"]
        assert payload["olderThanDays"] == 0 and payload["keepLatest"] == 0
    asyncio.run(check())
