from __future__ import annotations

from typing import Literal

from ..tool_registry import register_public_tool
from .. import mcp_stdio_server as runtime

mcp = runtime.mcp
_get_facade = runtime._get_facade
_payload = runtime._payload
_log_tool_call = runtime._log_tool_call
_log_tool_result = runtime._log_tool_result
_reject_write_if_unapproved = runtime._reject_write_if_unapproved

@mcp.tool(description="当前项目任务汇总及有界软停止。默认 dryRun=true 只读；执行需原目标/action/reason、expectedProjectPath 和一次性 confirmToken，受独立 aiQueueCleanupAllowed 授权控制。重复结束正常返回 ending/not_found，不重复收尾。All/* + force_clear_all 为软停止全部，60 秒总预算；保留预览 requestId，以 force_clear_status 观察原请求。软停止失败、超时或目标不支持时保留原结果，不触发重启。服务重启须另行明确请求。不再提供 recover/release/abandon 行政处置。")
async def unity_queue_cleanup(targetType: str = "", targetId: str = "", action: str = "",
                              reason: str = "", dryRun: bool = True, confirmToken: str = "",
                              expectedProjectPath: str = ""):
    r = await _get_facade().queue_cleanup(target_type=targetType, target_id=targetId, action=action,
        reason=reason, dry_run=dryRun, confirm_token=confirmToken, expected_project_path=expectedProjectPath)
    return _payload(r)

@mcp.tool(
    description="检查 Unity 连接、编译和目标 Editor 模式。默认 automatic 可能切换模式；requiredEditorMode=any 不要求切换模式。结合 ready、contextAuthoritative、contextStale、blockedReason 和 nextAction 判断就绪。"
)
async def unity_ensure_ready(timeoutS: float = 120, requiredEditorMode: str = "edit", editorModeControl: str = "automatic"):
    _log_tool_call("unity_ensure_ready", {"timeoutS": timeoutS})
    r = await _get_facade().ensure_ready(timeout_s=timeoutS, required_editor_mode=requiredEditorMode, editor_mode_control=editorModeControl)
    return _log_tool_result("unity_ensure_ready", _payload(r))

@mcp.tool(
    description=(
        "带固定总期限执行另一个 MCP 工具；仅幂等且非破坏性工具可重试。"
        "超时返回原任务失败，不触发重启或额外的连接恢复等待；业务取消和清理由专用工具处理。"
    )
)
async def unity_task_execute(
    taskName: str,
    toolName: str,
    toolArgs: dict | None = None,
    timeoutS: float = 600,
    maxTotalS: float = 1200,
    retryCount: int = 1,
):
    _log_tool_call(
        "unity_task_execute",
        {
            "taskName": taskName,
            "toolName": toolName,
            "toolArgs": toolArgs,
            "timeoutS": timeoutS,
            "maxTotalS": maxTotalS,
            "retryCount": retryCount,
        },
    )
    r = await _get_facade().task_execute(
        task_name=taskName,
        tool_name=toolName,
        tool_args=toolArgs,
        timeout_s=timeoutS,
        max_total_s=maxTotalS,
        retry_count=retryCount,
    )
    return _log_tool_result("unity_task_execute", _payload(r))

@mcp.tool(description="异步启动有界任务并返回 taskId。测试/包验收要求 retryCount=0；保存 runGuid、原期限和历史摘要。服务重启不恢复活动任务或观察器，普通重连不延长期限。")
async def unity_task_start(
    taskName: str,
    toolName: str,
    toolArgs: dict | None = None,
    timeoutS: float = 600,
    retryCount: int = 0,
):
    _log_tool_call("unity_task_start", {"taskName": taskName, "toolName": toolName, "timeoutS": timeoutS, "retryCount": retryCount})
    r = await _get_facade().task_start(
        task_name=taskName,
        tool_name=toolName,
        tool_args=toolArgs,
        timeout_s=timeoutS,
        retry_count=retryCount,
    )
    return _log_tool_result("unity_task_start", _payload(r))

@mcp.tool(description="读取异步 UPilot 任务的状态、阶段、耗时、结果或错误。")
async def unity_task_status(taskId: str, detailLevel: str = "summary"):
    _log_tool_call("unity_task_status", {"taskId": taskId, "detailLevel": detailLevel})
    r = await _get_facade().task_status(task_id=taskId, detail_level=detailLevel)
    return _log_tool_result("unity_task_status", _payload(r))

@mcp.tool(description="请求一次有界软停止。重复请求正常返回 ending/not_found；收尾失败或超时仍终结任务，不冒充业务成功或底层已停止。不支持协作停止时明确报告，只有授权的自动升级才硬停止当前项目。")
async def unity_task_cancel(taskId: str):
    _log_tool_call("unity_task_cancel", {"taskId": taskId})
    r = await _get_facade().task_cancel(task_id=taskId)
    return _log_tool_result("unity_task_cancel", _payload(r))

@mcp.tool(description="列出 Unity Bridge 最近操作，包含阶段、步骤、耗时、错误和卡住状态。")
async def unity_operation_list(status: str = "", limit: int = 50):
    _log_tool_call("unity_operation_list", {"status": status, "limit": limit})
    r = await _get_facade().operation_list(status=status, limit=limit)
    return _log_tool_result("unity_operation_list", _payload(r))

@mcp.tool(description="按 commandId 读取一个 Unity Bridge 操作的完整步骤和计时。")
async def unity_operation_get(commandId: str):
    _log_tool_call("unity_operation_get", {"commandId": commandId})
    r = await _get_facade().operation_get(command_id=commandId)
    return _log_tool_result("unity_operation_get", _payload(r))

@mcp.tool(description="通过唯一 Flow owner 启动完整 jobSpec.flowPlan 一次；当前 Core 必须明确验证可执行并通过运行时准入。只接受当前 schema 2 计划。保留项目身份、原期限和资源所有权；通用回调及 Task 包装仍禁用。")
async def unity_operation_start(jobSpec: dict):
    _log_tool_call("unity_operation_start", {"jobSpec": jobSpec})
    r = await _get_facade().operation_start(job_spec=jobSpec)
    return _log_tool_result("unity_operation_start", _payload(r))

@mcp.tool(description="只读预检完整 jobSpec.flowPlan；编译计划、预算和 executionSupported 来自当前 Core，不创建 Operation、Run、Capture 或执行业务 Step。stepPlan/suitePlan 已退役；通用回调仍禁用。")
async def unity_operation_validate(jobSpec: dict, inspectReflection: bool = True):
    _log_tool_call("unity_operation_validate", {"jobSpec": jobSpec, "inspectReflection": inspectReflection})
    r = await _get_facade().operation_validate(job_spec=jobSpec, inspect_reflection=inspectReflection)
    return _log_tool_result("unity_operation_validate", _payload(r))

@mcp.tool(description="只读发现 Flow Runner 根目录内的 .flow.json/.flow.yaml、已编译 C# 来源声明及已注册 Step；保留旧 definitions。sources 未验证，C# 工厂不执行。detailLevel=summary 返回来源、测试项、Step 摘要和不可用原因；默认 full 含完整 Step 参数。")
async def unity_automation_tests_catalog(detailLevel: Literal["summary", "full"] = "full"):
    _log_tool_call("unity_automation_tests_catalog", {"detailLevel": detailLevel})
    r = await _get_facade().automation_tests_catalog(detail_level=detailLevel)
    return _log_tool_result("unity_automation_tests_catalog", _payload(r))

@mcp.tool(description="观察原有 Flow Operation 的状态、业务结果及资源释放证据，不重放执行。")
async def unity_operation_status(operationId: str, detailLevel: str = "summary", maxTailChars: int = 2000, includeRawState: bool = False):
    _log_tool_call("unity_operation_status", {"operationId": operationId, "detailLevel": detailLevel, "maxTailChars": maxTailChars, "includeRawState": includeRawState})
    r = await _get_facade().operation_status(operation_id=operationId, detail_level=detailLevel, max_tail_chars=maxTailChars, include_raw_state=includeRawState)
    return _log_tool_result("unity_operation_status", _payload(r))

@mcp.tool(
    description=(
        "等待已有通用长作业直到终态、等待窗口结束或疑似卡住；原执行及收尾期限不可续期，无法取得结果则中止，不启动恢复或重放。只返回 phase/status/error/"
        "failureSignature/artifact 变化摘要，并在终态收集 artifacts。"
    )
)
async def unity_operation_wait(
    operationId: str,
    timeoutSec: float | None = None,
    pollIntervalSec: float | None = None,
    returnOnSuspectedStuck: bool = True,
    detailLevel: str = "summary",
    maxTailChars: int = 2000,
    includeRawState: bool = False,
):
    _log_tool_call(
        "unity_operation_wait",
        {
            "operationId": operationId,
            "timeoutSec": timeoutSec,
            "pollIntervalSec": pollIntervalSec,
            "returnOnSuspectedStuck": returnOnSuspectedStuck,
            "detailLevel": detailLevel,
            "maxTailChars": maxTailChars,
            "includeRawState": includeRawState,
        },
    )
    r = await _get_facade().operation_wait(
        operation_id=operationId,
        timeout_s=timeoutSec,
        poll_interval_s=pollIntervalSec,
        return_on_suspected_stuck=returnOnSuspectedStuck,
        detail_level=detailLevel,
        max_tail_chars=maxTailChars,
        include_raw_state=includeRawState,
    )
    return _log_tool_result("unity_operation_wait", _payload(r))

@mcp.tool(description="请求取消一个通用长作业；成功仅表示 cancel 已接受，仍需 statusCall 确认业务退出和 cleanup 完成后才进入终态。重复调用幂等。")
async def unity_operation_cancel(operationId: str):
    _log_tool_call("unity_operation_cancel", {"operationId": operationId})
    r = await _get_facade().operation_cancel(operation_id=operationId)
    return _log_tool_result("unity_operation_cancel", _payload(r))

@mcp.tool(description="读取作业状态 artifacts 中显式声明的 {kind:file,path:...} 文件，核验项目范围、大小和 hash；attachments 使用相同声明的数组。其他值仅作为元数据，artifactRules 仅支持 readReportTailLines。")
async def unity_operation_collect_artifacts(operationId: str, detailLevel: str = "summary", maxTailChars: int = 2000, includeRawState: bool = False):
    _log_tool_call("unity_operation_collect_artifacts", {"operationId": operationId, "detailLevel": detailLevel, "maxTailChars": maxTailChars, "includeRawState": includeRawState})
    r = await _get_facade().operation_collect_artifacts(operation_id=operationId, detail_level=detailLevel, max_tail_chars=maxTailChars, include_raw_state=includeRawState)
    return _log_tool_result("unity_operation_collect_artifacts", _payload(r))

@mcp.tool(description="通过 Unity 当前 UPM 模板只读检查全部五个 Agent/Skill 目标，不创建目录或元数据。")
async def unity_agent_integrations_check():
    _log_tool_call("unity_agent_integrations_check", {})
    r = await _get_facade().agent_integrations_check()
    return _log_tool_result("unity_agent_integrations_check", _payload(r))

@mcp.tool(description="同步全部五个 Agent/Skill 目标；默认 apply=false 只预览。apply=true 需项目写授权；自动备份本地定制，逐目标验证及回滚。")
async def unity_agent_integrations_sync(apply: bool = False):
    _log_tool_call("unity_agent_integrations_sync", {"apply": apply})
    if apply:
        rejected = _reject_write_if_unapproved("unity_agent_integrations_sync")
        if rejected is not None:
            return rejected
    r = await _get_facade().agent_integrations_sync(apply=apply)
    return _log_tool_result("unity_agent_integrations_sync", _payload(r))

@mcp.tool(
    description=(
        "在 Unity 主线程延迟指定毫秒（不阻塞 Python）。用于等待编辑器布局；"
        "delayMs 最大 120000。"
    ),
)
async def unity_editor_delay(delayMs: int = 100):
    _log_tool_call("unity_editor_delay", {"delayMs": delayMs})
    r = await _get_facade().editor_delay(delay_ms=delayMs)
    return _log_tool_result("unity_editor_delay", _payload(r))

_DESTRUCTIVE_TOOLS = {"unity_agent_integrations_sync"}
_NON_IDEMPOTENT_TOOLS = {
    "unity_queue_cleanup",
    "unity_operation_start",
    "unity_operation_wait",
    "unity_operation_cancel",
    "unity_agent_integrations_sync",
}
for _name, _value in list(globals().items()):
    if not callable(_value) or not _name.startswith("unity_"):
        continue
    register_public_tool(
        _name,
        public_handler=_value,
        destructive=_name in _DESTRUCTIVE_TOOLS,
        requires_unity_connection=False if _name == "unity_queue_cleanup" else None,
        requires_write_access=False if _name == "unity_agent_integrations_sync" else None,
        write_access_predicate=(lambda args: bool(args.get("apply", False))) if _name == "unity_agent_integrations_sync" else None,
        write_access_condition="apply=true" if _name == "unity_agent_integrations_sync" else "",
        idempotent=_name not in (_DESTRUCTIVE_TOOLS | _NON_IDEMPOTENT_TOOLS),
        play_mode_policy="allowed",
        feature="core",
    )
