from __future__ import annotations

import asyncio

from .dispatcher import CommandDispatcher
from .domain.build_service import BuildDomainService
from .domain.analysis_service import ProjectAnalysisDomainService
from .domain.compile_service import CompileDomainService
from .domain.execution_service import ExecutionDomainService
from .domain.reflection_service import ReflectionDomainService
from .domain.resource_service import ResourceDomainService
from .domain.screenshot_service import ScreenshotDomainService
from .domain.snapshot_service import SnapshotDomainService
from .domain.fast_capture_service import FastCaptureDomainService
from .domain.assetprobe_service import AssetProbeDomainService
from .domain.editor_plugin_service import EditorPluginDomainService
from .domain.status_service import StatusDomainService
from .domain.task_service import TaskDomainService
from .domain.test_service import TestDomainService
from .domain.queue_service import QueueDomainService
from .domain.update_service import UpdateDomainService
from .server import WsOrchestratorServer


class McpToolFacade(
    UpdateDomainService,
    QueueDomainService,
    StatusDomainService,
    ProjectAnalysisDomainService,
    CompileDomainService,
    ExecutionDomainService,
    ResourceDomainService,
    ReflectionDomainService,
    TaskDomainService,
    ScreenshotDomainService,
    SnapshotDomainService,
    FastCaptureDomainService,
    AssetProbeDomainService,
    EditorPluginDomainService,
    TestDomainService,
    BuildDomainService,
):
    """Composition root for the MCP domain services."""

    def __init__(self, server: WsOrchestratorServer) -> None:
        self.server = server
        self.dispatcher = CommandDispatcher(transport=server, state=server.state)
        self._async_tasks: dict[str, dict] = {}
        self._async_task_handles: dict[str, asyncio.Task] = {}
        self._operations: dict[str, dict] = {}
        self._operation_failure_history: dict[str, int] = {}
        self._write_batch_resume_task: asyncio.Task | None = None
        self._hang_capture_tasks: dict[str, asyncio.Task] = {}
        server.on_editor_execution_state = self._on_editor_execution_state
