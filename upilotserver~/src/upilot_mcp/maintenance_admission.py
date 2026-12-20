"""Classify requests for the owning connection controller; contains no writable state."""
from __future__ import annotations


_READ_TOOLS = frozenset({
    "unity_assetprobe_operations_catalog", "unity_assetprobe_operation_status", "unity_assetprobe_operation_results",
    "unity_monohook_tracing_status",
    "unity_mcp_status", "unity_capabilities_get", "unity_tools_find", "unity_tool_call", "unity_client_config_diagnose",
    "unity_upilot_update", "unity_upilot_update_status", "unity_editor_state", "unity_queue_inventory",
    "unity_test_status", "unity_test_results", "unity_build_status", "unity_compile_status",
    "unity_compile_errors", "unity_console_get", "unity_console_search", "unity_console_logs_search",
    "unity_console_logs_tail", "unity_console_capture_status", "unity_console_capture_read", "unity_console_capture_list",
    "unity_package_list", "unity_package_search", "unity_script_read", "unity_hang_status",
    "unity_operation_status", "unity_task_status", "unity_write_batch_status",
    "unity_flow_status", "unity_flow_validate", "unity_flow_yaml_import", "unity_upilot_flow_validate", "unity_upilot_flow_results", "unity_upilot_flow_status",
    "unity_upilot_flow_executions", "unity_upilot_flow_list",
})
_CONTROL_TOOLS = frozenset({
    "unity_assetprobe_operation_cancel", "unity_monohook_tracing_ui_stop",
    "unity_service_restart", "unity_queue_cleanup", "unity_task_cancel", "unity_operation_cancel",
    "unity_test_cancel", "unity_build_cancel", "unity_console_capture_stop",
    "unity_upilot_flow_cancel", "unity_upilot_flow_stop", "unity_upilot_flow_force_cleanup",
})
_READ_COMMANDS = frozenset({
    "assetprobe.operations.catalog", "assetprobe.operations.status", "assetprobe.operations.results",
    "monohook.tracing.status",
    "resource.editorState", "capabilities.list", "queue.snapshot", "build.status", "test.status", "test.results",
    "compile.errors.get", "console.capture.observe", "console.capture.status", "console.capture.read", "console.capture.list",
    "console.logs.search", "console.logs.tail", "package.list", "package.search", "script.read", "upilot.update.status",
    "automation.flow.status", "automation.flow.yaml.import", "automation.flow.source.validate", "automation.flow.validate", "automation.flow.admission", "automation.flow.state", "automation.flow.artifacts",
})
_CONTROL_COMMANDS = frozenset({
    "assetprobe.operations.cancel", "monohook.tracing.ui.stop",
    "service.restart", "test.cancel", "build.cancel", "console.capture.stop", "automation.flow.cancel",
})


def controller_block(server, effect: str, owner_id: str = "", kind: str = "") -> dict | None:
    controller = getattr(server, "connection", None)
    allows = getattr(controller, "admission_allows", None)
    if not callable(allows) or allows(effect, owner_id, kind):
        return None
    snapshot = controller.snapshot()
    return {"maintenanceOwnerId": snapshot.maintenance_owner_id, "maintenanceKind": snapshot.maintenance_kind,
            "maintenanceDeadlineAtUtcMs": snapshot.maintenance_deadline_at_utc_ms,
            "outcome": "not_sent", "sideEffectsMayHaveOccurred": False,
            "nextAction": "Observe the current maintenance owner; no work was stopped or queued by this request."}


def tool_block(server, name: str) -> dict | None:
    return controller_block(server, "observe" if name in _READ_TOOLS else
                            "manager_control" if name in _CONTROL_TOOLS else "business")


def command_block(server, name: str, payload: dict) -> dict | None:
    if name == "upilot.update":
        return controller_block(server, "maintenance", str(payload.get("updateId") or ""), "package_update")
    return controller_block(server, "observe" if name in _READ_COMMANDS else
                            "manager_control" if name in _CONTROL_COMMANDS else "business")
