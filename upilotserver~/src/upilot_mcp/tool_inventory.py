"""Read-only display projection of the public MCP registrations."""

from __future__ import annotations

import hashlib
import json
from collections.abc import Callable, Iterable
from typing import Any

from .tool_registry import ToolDescriptor

PROTOCOL_VERSION = 1
PAGE_SIZE = 128
MAX_PAGE_BYTES = 512 * 1024

# Grouping follows user tasks. Execution location is independent of grouping.
_GROUPS = {
    "diagnostics": ("基础诊断", "mcp capabilities client tools hang ensure service"),
    "analysis": ("项目与脚本分析", "script project"),
    "config": ("配置文件", "config"),
    "scene": ("场景与对象", "scene gameobject component selection prefab"),
    "asset": ("资源与材质", "asset material shader texture model avatar animator"),
    "editor": ("编辑器操作", "editor sceneview menu open playmode drag keyboard mouse"),
    "capture": ("画面与性能", "snapshot screenshot profiler"),
    "compile": ("编译、测试与构建", "compile safe test build verify write sync"),
    "execution": ("脚本执行与反射", "execution reflection type"),
    "automation": ("任务与批处理", "task batch operation queue automation tool"),
    "flow": ("Flow 自动化", "flow"),
    "monohook": ("Tracer 调用追踪", "monohook"),
    "navmesh": ("导航网格", "navmesh"),
    "package": ("包与集成", "package agent upilot"),
    "assetprobe": ("AssetProbe 资源工作台", ""),
    "memory-explorer": ("Memory Explorer 内存分析", ""),
    "ugui-layout": ("UGUI Layout 布局工作台", ""),
    "rendering-diagnostics": ("Rendering Diagnostics 渲染诊断", ""),
    "other": ("其他 MCP 工具", ""),
}
_MODULE_FOR_CATEGORY = {
    category: module
    for module, (_, categories) in _GROUPS.items()
    for category in categories.split()
}
_EDITOR_EXTENSIONS = frozenset({
    "assetprobe", "memory-explorer", "ugui-layout", "rendering-diagnostics",
})

# Exact public tool names identify implementations with verified execution locations.
# New or ambiguous routes can omit this metadata until their ownership is verified.
_SERVER_TOOLS = frozenset({
    "unity_mcp_status", "unity_client_config_diagnose", "unity_tools_find",
    "unity_hang_status", "unity_hang_capture", "unity_hang_capture_status",
    "unity_script_analyze", "unity_script_dependency_graph", "unity_project_stack_detect",
    "unity_config_csv_get", "unity_config_csv_patch",
})
_COORDINATED_TOOLS = frozenset({
    "unity_capabilities_get", "unity_safe_compile_and_wait", "unity_write_batch_register",
    "unity_write_batch_status", "unity_upilot_acceptance_run",
})
_EDITOR_CATEGORIES = frozenset({
    "scene", "gameobject", "component", "selection", "prefab", "navmesh", "monohook",
})
_TITLES = {
    "unity_hang_status": "Unity 挂起状态",
    "unity_mcp_status": "MCP 连接状态",
    "unity_script_analyze": "分析 C# 脚本",
    "unity_script_dependency_graph": "查询脚本依赖",
    "unity_project_stack_detect": "检测项目技术栈",
    "unity_config_csv_get": "读取 CSV 配置",
    "unity_config_csv_patch": "修改 CSV 配置",
}


class ToolInventoryExporter:
    def __init__(
        self,
        tools: Callable[[], Iterable[Any]],
        descriptors: Callable[[], Iterable[ToolDescriptor]],
    ) -> None:
        self._tools = tools
        self._descriptors = descriptors
        self._rows: tuple[dict, ...] = ()
        self._revision = ""
        self._unregistered_descriptors = 0

    def _refresh(self) -> None:
        descriptors = {item.name: item for item in self._descriptors()}
        rows = []
        for tool in sorted(self._tools(), key=lambda item: item.name):
            descriptor = descriptors.pop(tool.name, None)
            feature = descriptor.feature if descriptor else ""
            category = descriptor.category if descriptor else ""
            module = feature if feature in _EDITOR_EXTENSIONS else _MODULE_FOR_CATEGORY.get(category, "other")
            backend = (
                "server" if tool.name in _SERVER_TOOLS else
                "serverAndUnity" if tool.name in _COORDINATED_TOOLS else
                "unity" if feature in _EDITOR_EXTENSIONS or category in _EDITOR_CATEGORIES else
                "unknown"
            )
            title = getattr(tool, "title", None)
            rows.append({
                "name": tool.name, "displayName": _TITLES.get(tool.name, title or "")[:160],
                "moduleId": module, "moduleTitle": _GROUPS[module][0],
                "fixedEnabled": module not in _EDITOR_EXTENSIONS and module != "other",
                "executionBackend": backend, "registered": True,
                "descriptionSummary": " ".join((tool.description or "").split())[:480],
                "descriptorKnown": descriptor is not None,
                "requiresUnityConnection": bool(descriptor and descriptor.requires_unity_connection),
                "requiresWriteAccess": bool(descriptor and descriptor.requires_write_access),
                "conditionalWriteAccess": bool(descriptor and descriptor.write_access_condition),
                "requiredEditorMode": descriptor.required_editor_mode if descriptor else "",
                "playModePolicy": descriptor.play_mode_policy if descriptor else "",
                "requirements": [str(item)[:160] for item in descriptor.capability_requirements[:8]] if descriptor else [],
            })
        self._unregistered_descriptors = len(descriptors)
        data = json.dumps([rows, self._unregistered_descriptors], ensure_ascii=False, separators=(",", ":"))
        self._revision = hashlib.sha256(data.encode("utf-8")).hexdigest()
        self._rows = tuple(rows)

    def read_page(self, request: dict) -> dict:
        if not isinstance(request, dict):
            return {"error": "invalid_request"}
        version, offset, revision = request.get("version"), request.get("offset"), request.get("revision", "")
        if type(version) is not int or version != PROTOCOL_VERSION:
            return {"error": "unsupported"}
        if type(offset) is not int or offset < 0 or not isinstance(revision, str) or len(revision) > 64:
            return {"error": "invalid_request"}
        if offset == 0:
            self._refresh()
        if not self._revision or (offset and revision != self._revision):
            return {"error": "revision_changed"}
        total = len(self._rows)
        if offset and offset >= total:
            return {"error": "invalid_offset"}
        unchanged = offset == 0 and revision == self._revision
        end = offset if unchanged else min(offset + PAGE_SIZE, total)
        page = {
            "version": PROTOCOL_VERSION, "revision": self._revision, "total": total, "offset": offset,
            "unchanged": unchanged, "unregisteredDescriptorCount": self._unregistered_descriptors,
        }
        while True:
            page.update(tools=self._rows[offset:end], nextOffset=end if not unchanged and end < total else -1)
            # Reserve space for the identity, runtime observation and WS envelope.
            if len(json.dumps(page, ensure_ascii=False).encode("utf-8")) <= MAX_PAGE_BYTES - 16 * 1024:
                return page
            if end <= offset + 1:
                return {"error": "tool_summary_too_large"}
            end = offset + (end - offset) // 2
