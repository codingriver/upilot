from __future__ import annotations

from ..tool_registry import register_public_tool
from .. import mcp_stdio_server as runtime

mcp = runtime.mcp
_get_facade = runtime._get_facade
_payload = runtime._payload
_log_tool_call = runtime._log_tool_call
_log_tool_result = runtime._log_tool_result
_reject_compile_in_playmode = runtime._reject_compile_in_playmode
CONFIG = runtime.CONFIG

@mcp.tool(
    description=(
        "强制请求一次 Unity 增量脚本编译：先 AssetDatabase.Refresh，再调用 RequestScriptCompilation。"
        "这不是 Clean Build，不会绕过断连、PlayMode、活动编译或状态过期保护。"
        "修改代码后优先登记 unity_write_batch_register(compileWhenEditMode=true)，"
        "手动诊断优先使用 unity_safe_compile_and_wait。"
    )
)
async def unity_compile():
    _log_tool_call("unity_compile", {})
    rejected = await _reject_compile_in_playmode("unity_compile")
    if rejected is not None:
        return rejected
    r = await _get_facade().compile()
    return _log_tool_result("unity_compile", _payload(r))

@mcp.tool(description="获取最近一次编译状态。")
async def unity_compile_status(compileRequestId: str = ""):
    _log_tool_call("unity_compile_status", {"compileRequestId": compileRequestId})
    r = await _get_facade().compile_status(compile_request_id=compileRequestId)
    return _log_tool_result("unity_compile_status", _payload(r))

@mcp.tool(description="获取最近一次结构化编译错误（仅 live，不回退缓存）。")
async def unity_compile_errors(compileRequestId: str = "", includeWarnings: bool = False):
    _log_tool_call("unity_compile_errors", {"compileRequestId": compileRequestId, "includeWarnings": includeWarnings})
    r = await _get_facade().compile_errors(compile_request_id=compileRequestId, include_warnings=includeWarnings)
    return _log_tool_result("unity_compile_errors", _payload(r))

@mcp.tool(
    description=(
        "等待 Unity 脚本编译结束。优先使用 Bridge 推送的 compile.started/finished 与 compile.pipeline.* 信号（wait_for_compile_idle），"
        "再以指数退避轮询 resource.editorState。preferEvents=false 可仅用轮询。返回 waitMode：immediate|event|poll|timeout。"
    ),
)
async def unity_compile_wait(
    timeoutS: float = 300,
    pollIntervalS: float = 1.0,
    preferEvents: bool = True,
):
    _log_tool_call(
        "unity_compile_wait",
        {
            "timeoutS": timeoutS,
            "pollIntervalS": pollIntervalS,
            "preferEvents": preferEvents,
        },
    )
    r = await _get_facade().compile_wait(
        timeout_s=timeoutS,
        poll_interval_s=pollIntervalS,
        prefer_events=preferEvents,
    )
    return _log_tool_result("unity_compile_wait", _payload(r))

@mcp.tool(
    description=(
        "在 Unity 编辑器侧单命令阻塞等待：直到 EditorApplication.isCompiling 为 false（任意来源的编译）。"
        "timeoutMs 默认 300000。适合需要与编辑器内部状态严格对齐的场景。"
    ),
)
async def unity_compile_wait_editor(timeoutMs: int = 300000):
    _log_tool_call("unity_compile_wait_editor", {"timeoutMs": timeoutMs})
    r = await _get_facade().compile_wait_editor(timeout_ms=timeoutMs)
    return _log_tool_result("unity_compile_wait_editor", _payload(r))

@mcp.tool(
    description=(
        "安全编译等待：触发编译后等待完成，并在 Domain Reload 后双重验证编译错误。"
        "Unity 侧会将编译错误持久化到磁盘，Domain Reload 后从磁盘恢复，避免假编译成功。"
        "用于显式手动编译；代码落盘后优先登记 unity_write_batch_register 并观察原批次，避免重复触发编译。"
    ),
)
async def unity_safe_compile_and_wait(
    timeoutS: float = 300,
    pollIntervalS: float = 1.0,
    preferEvents: bool = True,
    postCompileDelayS: float = 3.0,
    writeBatchId: str = "",
    writeBatchCreatedAt: int = 0,
    compileOperationId: str = "",
):
    _log_tool_call(
        "unity_safe_compile_and_wait",
        {
            "timeoutS": timeoutS,
            "pollIntervalS": pollIntervalS,
            "preferEvents": preferEvents,
            "postCompileDelayS": postCompileDelayS,
            "writeBatchId": writeBatchId,
            "writeBatchCreatedAt": writeBatchCreatedAt,
            "compileOperationId": compileOperationId,
        },
    )
    facade = _get_facade()
    invocation_state = facade.server.state.execution_state(
        stale_after_ms=CONFIG.context_stale_ms
    )
    invocation_phase = str(invocation_state.get("compilePhase") or "").lower()
    invocation_compile_request_id = str(
        invocation_state.get("compileRequestId") or ""
    )
    attach_compile_request_id = ""
    if invocation_compile_request_id and (
        invocation_phase in {"queued", "compiling", "compiler_finished", "domain_reload", "verifying"}
        or (
            invocation_phase in {"completed", "failed"}
            and (
                not invocation_state.get("authoritative")
                or invocation_state.get("isStale")
            )
        )
    ):
        attach_compile_request_id = invocation_compile_request_id
    rejected = await _reject_compile_in_playmode("unity_safe_compile_and_wait")
    if rejected is not None:
        return rejected
    r = await facade.safe_compile_and_wait(
        timeout_s=timeoutS,
        poll_interval_s=pollIntervalS,
        prefer_events=preferEvents,
        post_compile_delay_s=postCompileDelayS,
        attach_compile_request_id=attach_compile_request_id,
        write_batch_id=writeBatchId,
        write_batch_created_at=writeBatchCreatedAt,
        compile_operation_id=compileOperationId,
    )
    return _log_tool_result("unity_safe_compile_and_wait", _payload(r))

_PLAYMODE_BLOCKED = {"unity_compile", "unity_safe_compile_and_wait"}
for _name, _value in list(globals().items()):
    if not callable(_value) or not _name.startswith("unity_"):
        continue
    register_public_tool(
        _name,
        public_handler=_value,
        destructive=False,
        idempotent=True,
        play_mode_policy="blocked" if _name in _PLAYMODE_BLOCKED else "allowed",
        feature="core",
    )
