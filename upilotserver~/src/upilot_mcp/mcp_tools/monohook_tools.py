from __future__ import annotations

from typing import Annotated, Literal

from pydantic import Field, StrictBool, StrictInt, StrictStr

from ..assetprobe_contract import OperationIdentity
from ..monohook_ui_contract import TargetInstanceId, ObservationSource
from ..tool_registry import register_public_tool
from .. import mcp_stdio_server as runtime

mcp = runtime.mcp
_get_facade = runtime._get_facade
_payload = runtime._payload
_log_tool_call = runtime._log_tool_call
_log_tool_result = runtime._log_tool_result


@mcp.tool(description="读取 UPilot 追踪器配置、点位、过滤诊断和事件计数，以及 UI 属性能力 uiPropertyCatalog、临时诊断 uiDiagnostics 和 Unity serviceLifetime。不安装 Hook 或修改配置。")
async def unity_monohook_tracing_status():
    _log_tool_call("unity_monohook_tracing_status", {})
    result = await _get_facade().monohook_tracing_status()
    return _log_tool_result("unity_monohook_tracing_status", _payload(result))


@mcp.tool(description="修改 UPilot 追踪器点位、堆栈模式、全局过滤器和可选点位覆盖；apply 默认 false，仅保存配置，不安装或卸载 Hook。")
async def unity_monohook_tracing_configure(
    pointIds: list[str] | None = None,
    updatePointEnabled: bool = False,
    enabled: bool = False,
    setStackTraceCaptureMode: bool = False,
    stackTraceCaptureMode: str = "Disabled",
    updatePointStackTraceSelection: bool = False,
    captureStackTrace: bool = False,
    updatePerObjectRateLimit: bool = False,
    enablePerObjectRateLimit: bool = False,
    maxEventsPerObjectPerSecond: int = 100,
    updateDuplicateSuppression: bool = False,
    suppressDuplicateEvents: bool = False,
    duplicateEventWindowMilliseconds: int = 100,
    setMasterEnabled: bool = False,
    masterEnabled: bool = True,
    updateAutoInjectEnabled: bool = False,
    autoInjectEnabled: bool = False,
    setGlobalFilterProfile: bool = False,
    globalFilterProfileId: str = "",
    updatePointFilterOverridesEnabled: bool = False,
    pointFilterOverridesEnabled: bool = False,
    updatePointFilterProfile: bool = False,
    pointFilterProfileId: str = "",
    replaceFilterProfiles: bool = False,
    filterProfiles: list[dict] | None = None,
    resetFilterStatistics: bool = False,
    apply: bool = False,
):
    args = {
        "pointIds": pointIds or [],
        "updatePointEnabled": updatePointEnabled,
        "enabled": enabled,
        "setStackTraceCaptureMode": setStackTraceCaptureMode,
        "stackTraceCaptureMode": stackTraceCaptureMode,
        "updatePointStackTraceSelection": updatePointStackTraceSelection,
        "captureStackTrace": captureStackTrace,
        "updatePerObjectRateLimit": updatePerObjectRateLimit,
        "enablePerObjectRateLimit": enablePerObjectRateLimit,
        "maxEventsPerObjectPerSecond": maxEventsPerObjectPerSecond,
        "updateDuplicateSuppression": updateDuplicateSuppression,
        "suppressDuplicateEvents": suppressDuplicateEvents,
        "duplicateEventWindowMilliseconds": duplicateEventWindowMilliseconds,
        "setMasterEnabled": setMasterEnabled,
        "masterEnabled": masterEnabled,
        "updateAutoInjectEnabled": updateAutoInjectEnabled,
        "autoInjectEnabled": autoInjectEnabled,
        "setGlobalFilterProfile": setGlobalFilterProfile,
        "globalFilterProfileId": globalFilterProfileId,
        "updatePointFilterOverridesEnabled": updatePointFilterOverridesEnabled,
        "pointFilterOverridesEnabled": pointFilterOverridesEnabled,
        "updatePointFilterProfile": updatePointFilterProfile,
        "pointFilterProfileId": pointFilterProfileId,
        "replaceFilterProfiles": replaceFilterProfiles,
        "filterProfiles": filterProfiles or [],
        "resetFilterStatistics": resetFilterStatistics,
        "apply": apply,
    }
    _log_tool_call("unity_monohook_tracing_configure", args)
    result = await _get_facade().monohook_tracing_configure(
        point_ids=pointIds,
        update_point_enabled=updatePointEnabled,
        enabled=enabled,
        set_stack_trace_capture_mode=setStackTraceCaptureMode,
        stack_trace_capture_mode=stackTraceCaptureMode,
        update_point_stack_trace_selection=updatePointStackTraceSelection,
        capture_stack_trace=captureStackTrace,
        update_per_object_rate_limit=updatePerObjectRateLimit,
        enable_per_object_rate_limit=enablePerObjectRateLimit,
        max_events_per_object_per_second=maxEventsPerObjectPerSecond,
        update_duplicate_suppression=updateDuplicateSuppression,
        suppress_duplicate_events=suppressDuplicateEvents,
        duplicate_event_window_milliseconds=duplicateEventWindowMilliseconds,
        set_master_enabled=setMasterEnabled,
        master_enabled=masterEnabled,
        update_auto_inject_enabled=updateAutoInjectEnabled,
        auto_inject_enabled=autoInjectEnabled,
        set_global_filter_profile=setGlobalFilterProfile,
        global_filter_profile_id=globalFilterProfileId,
        update_point_filter_overrides_enabled=updatePointFilterOverridesEnabled,
        point_filter_overrides_enabled=pointFilterOverridesEnabled,
        update_point_filter_profile=updatePointFilterProfile,
        point_filter_profile_id=pointFilterProfileId,
        replace_filter_profiles=replaceFilterProfiles,
        filter_profiles=filterProfiles,
        reset_filter_statistics=resetFilterStatistics,
        apply=apply,
    )
    return _log_tool_result("unity_monohook_tracing_configure", _payload(result))


@mcp.tool(description="读取 UPilot 追踪器事件；consume 默认 false，不消费窗口中的事件缓存；consume=true 会出队，不可自动重试。")
async def unity_monohook_tracing_events(maxCount: int = 100, consume: bool = False,
        diagnosticSessionId: StrictStr = "", propertyName: StrictStr = "", observationSource: ObservationSource = ""):
    args = {"maxCount": maxCount, "consume": consume, "diagnosticSessionId": diagnosticSessionId,
        "propertyName": propertyName, "observationSource": observationSource}
    _log_tool_call("unity_monohook_tracing_events", args)
    result = await _get_facade().monohook_tracing_events(max_count=maxCount, consume=consume,
        diagnostic_session_id=diagnosticSessionId, property_name=propertyName, observation_source=observationSource)
    return _log_tool_result("unity_monohook_tracing_events", _payload(result))


@mcp.tool(description="启动有界临时 UI 属性诊断。expectedServiceLifetime 来自 tracing_status.serviceLifetime，是 Unity 控制器服务寿命；targetInstanceIds 为十进制字符串，属性ID取自 uiPropertyCatalog。managed_call 才提供真实调用证据；sampled_delta 仅说明两次采样间变化、调用者未知。仅当前域内有效，不保存长期配置、不自动重新启动或重试。")
async def unity_monohook_tracing_ui_start(requestId: OperationIdentity, expectedServiceLifetime: OperationIdentity,
        targetInstanceIds: Annotated[list[TargetInstanceId], Field(min_length=1, max_length=128)],
        propertyNames: Annotated[list[StrictStr], Field(min_length=1)],
        scope: Literal["object", "subtree", "canvas"] = "object", captureCalls: StrictBool = True,
        sampleDeltas: StrictBool = False, durationSeconds: Annotated[float, Field(strict=True, gt=0, le=300, allow_inf_nan=False)] = 30,
        cleanupSeconds: Annotated[float, Field(strict=True, gt=0, le=10, allow_inf_nan=False)] = 10,
        onlyChanged: StrictBool = False, includeUnknown: StrictBool = True, captureStackTrace: StrictBool = False,
        stackTraceMaxFrames: Annotated[StrictInt, Field(ge=1, le=64)] = 16,
        stackTraceSampleEveryN: Annotated[StrictInt, Field(ge=1, le=10000)] = 1):
    args = {"requestId": requestId, "expectedServiceLifetime": expectedServiceLifetime,
        "targetInstanceIds": targetInstanceIds, "propertyNames": propertyNames, "scope": scope,
        "captureCalls": captureCalls, "sampleDeltas": sampleDeltas, "durationSeconds": durationSeconds,
        "cleanupSeconds": cleanupSeconds, "onlyChanged": onlyChanged, "includeUnknown": includeUnknown,
        "captureStackTrace": captureStackTrace, "stackTraceMaxFrames": stackTraceMaxFrames,
        "stackTraceSampleEveryN": stackTraceSampleEveryN}
    _log_tool_call("unity_monohook_tracing_ui_start", args)
    result = await _get_facade().monohook_tracing_ui_start(requestId, expectedServiceLifetime,
        targetInstanceIds, propertyNames, scope=scope, capture_calls=captureCalls, sample_deltas=sampleDeltas,
        duration_seconds=durationSeconds, cleanup_seconds=cleanupSeconds, only_changed=onlyChanged,
        include_unknown=includeUnknown, capture_stack_trace=captureStackTrace,
        stack_trace_max_frames=stackTraceMaxFrames, stack_trace_sample_every_n=stackTraceSampleEveryN)
    return _log_tool_result("unity_monohook_tracing_ui_start", _payload(result))


@mcp.tool(description="停止原 diagnosticSessionId 的临时 UI 诊断并观察原清理；停止接受不代表所有 Hook 或资源已释放。保留原清理期限，不重试或重新启动诊断。")
async def unity_monohook_tracing_ui_stop(diagnosticSessionId: OperationIdentity):
    _log_tool_call("unity_monohook_tracing_ui_stop", {"diagnosticSessionId": diagnosticSessionId})
    result = await _get_facade().monohook_tracing_ui_stop(diagnosticSessionId)
    return _log_tool_result("unity_monohook_tracing_ui_stop", _payload(result))


register_public_tool("unity_monohook_tracing_status", public_handler=unity_monohook_tracing_status, category="monohook", idempotent=True)
register_public_tool(
    "unity_monohook_tracing_configure",
    public_handler=unity_monohook_tracing_configure,
    category="monohook",
    idempotent=False,
    destructive=True,
    requires_write_access=True,
)
# Classification is tool-wide: an uncertain consuming read must never be replayed.
register_public_tool("unity_monohook_tracing_events", public_handler=unity_monohook_tracing_events, category="monohook", idempotent=False)
register_public_tool("unity_monohook_tracing_ui_start", public_handler=unity_monohook_tracing_ui_start,
    category="monohook", idempotent=False, destructive=True, requires_write_access=True)
register_public_tool("unity_monohook_tracing_ui_stop", public_handler=unity_monohook_tracing_ui_stop,
    category="monohook", idempotent=False, destructive=True, requires_write_access=True)
