from __future__ import annotations

from typing import Annotated, Any, Literal

from pydantic import BeforeValidator, Field, StrictBool, StrictInt, StrictStr, WithJsonSchema

from .. import mcp_stdio_server as runtime
from ..assetprobe_contract import (AuditType, AuditScope, AuditOptions, AuditRules, AuditResultFilters,
    SpriteAssetReference, OperationIdentity, inline_model_schema)
from ..tool_registry import register_public_tool


def _schema(model):
    return inline_model_schema(model)

ScopeInput = Annotated[dict[str, Any], BeforeValidator(lambda value: AuditScope.model_validate(value).model_dump()), WithJsonSchema(AuditScope.model_json_schema())]
# Keep explicitly supplied option fields: per-mode validation must reject irrelevant fields.
OptionsInput = Annotated[dict[str, Any], BeforeValidator(lambda value: AuditOptions.model_validate(value).model_dump(exclude_unset=True)), WithJsonSchema(AuditOptions.model_json_schema())]
RulesInput = Annotated[dict[str, Any], BeforeValidator(lambda value: AuditRules.model_validate(value).model_dump()), WithJsonSchema(_schema(AuditRules))]
FiltersInput = Annotated[dict[str, Any], BeforeValidator(lambda value: AuditResultFilters.model_validate(value).model_dump()), WithJsonSchema(AuditResultFilters.model_json_schema())]
ScanId = Annotated[StrictStr, Field(pattern=r"^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$")]
SpriteInput = Annotated[dict[str, Any], BeforeValidator(lambda value: SpriteAssetReference.model_validate(value).model_dump()), WithJsonSchema(SpriteAssetReference.model_json_schema())]


@runtime.mcp.tool(description="启动 AssetProbe 只读审计；插件默认关闭，必须人工启用。显式 auditType/scope/options/rules，不读取 GUI 选择或隐式配置。scanId 为调用方固定 UUID，expectedServerLifecycleId 来自首次提交前 status；重复相同输入观察原扫描，异输入拒绝。固定总期限含清理与报告；编译/重载中断不重放。丢失回执后使用原 scanId 查询，不包进 Task/Operation。")
async def unity_assetprobe_scan(scanId: ScanId, expectedServerLifecycleId: StrictStr,
                                auditType: AuditType, scope: ScopeInput,
                                options: OptionsInput | None = None, rules: RulesInput | None = None,
                                timeoutSec: Annotated[StrictInt, Field(ge=60, le=7200)] = 600):
    runtime._log_tool_call("unity_assetprobe_scan", {"scanId": scanId, "auditType": auditType,
        "scope": scope, "options": options, "rules": rules, "timeoutSec": timeoutSec,
        "expectedServerLifecycleId": expectedServerLifecycleId})
    result = await runtime._get_facade().assetprobe_scan(scanId, expectedServerLifecycleId, auditType, scope,
        options=options, rules=rules, timeout_sec=timeoutSec)
    return runtime._log_tool_result("unity_assetprobe_scan", runtime._payload(result))


@runtime.mcp.tool(description="只读观察原 AssetProbe scanId 的状态、原期限、扫描完整性、清理和报告证据。scanId 留空仅返回模块启用状态、21种审计及参数/范围目录；不启用插件，不创建扫描，不恢复队列。")
async def unity_assetprobe_status(scanId: StrictStr = ""):
    runtime._log_tool_call("unity_assetprobe_status", {"scanId": scanId})
    result = await runtime._get_facade().assetprobe_status(scanId)
    return runtime._log_tool_result("unity_assetprobe_status", runtime._payload(result))


@runtime.mcp.tool(description="分页读取 AssetProbe 终态快照（包括明确标记的失败/取消部分结果）；默认200条、最多1000条。业务问题与扫描失败分开统计；支持明细/Prefab汇总和显式筛选排序。continuationToken 绑定原快照和查询，后续保持条件不变；不重扫资产、不修改资产。")
async def unity_assetprobe_results(scanId: ScanId,
                                   pageSize: Annotated[StrictInt, Field(ge=1, le=1000)] = 200,
                                   view: Literal["detail", "prefabSummary"] = "detail",
                                   filters: FiltersInput | None = None, search: StrictStr = "",
                                   sortBy: Literal["Default", "Name", "Type", "Path", "Depth", "Status", "Size"] = "Default",
                                   descending: StrictBool = False, continuationToken: StrictStr = ""):
    runtime._log_tool_call("unity_assetprobe_results", {"scanId": scanId, "pageSize": pageSize, "view": view,
        "filters": filters, "search": search, "sortBy": sortBy, "descending": descending,
        "continuationToken": continuationToken})
    result = await runtime._get_facade().assetprobe_results(scanId, page_size=pageSize, view=view,
        filters=filters, search=search, sort_by=sortBy, descending=descending, continuation_token=continuationToken)
    return runtime._log_tool_result("unity_assetprobe_results", runtime._payload(result))


@runtime.mcp.tool(description="请求取消精确 AssetProbe scanId。接受取消不证明业务退出或资源释放；继续查询原status，保留原ID和期限。重复取消不重放扫描，不停止Server，不修改被审计资产。")
async def unity_assetprobe_cancel(scanId: ScanId):
    runtime._log_tool_call("unity_assetprobe_cancel", {"scanId": scanId})
    result = await runtime._get_facade().assetprobe_cancel(scanId)
    return runtime._log_tool_result("unity_assetprobe_cancel", runtime._payload(result))


for _name in ("unity_assetprobe_scan", "unity_assetprobe_status", "unity_assetprobe_results", "unity_assetprobe_cancel"):
    register_public_tool(_name, public_handler=globals()[_name], category="assetprobe",
        idempotent=_name != "unity_assetprobe_scan", destructive=False, requires_write_access=False,
        play_mode_policy="blocked" if _name == "unity_assetprobe_scan" else "allowed",
        required_editor_mode="edit" if _name == "unity_assetprobe_scan" else "any",
        feature="assetprobe", capability_requirements=("assetProbe.protocolVersion=1",))


@runtime.mcp.tool(description="只读查询 AssetProbe 操作目录、输入、效果和不可用原因；不启用插件，不创建计划或执行任务。")
async def unity_assetprobe_operations_catalog():
    runtime._log_tool_call("unity_assetprobe_operations_catalog", {})
    result = await runtime._get_facade().assetprobe_operations_catalog()
    return runtime._log_tool_result("unity_assetprobe_operations_catalog", runtime._payload(result))


@runtime.mcp.tool(description="查询原 taskId 或 requestId 的当前内存操作状态。结果不存在时人工查看日志和资产；不从历史记录重建任务，不推断成功或未修改。")
async def unity_assetprobe_operation_status(taskIdOrRequestId: OperationIdentity):
    runtime._log_tool_call("unity_assetprobe_operation_status", {"taskIdOrRequestId": taskIdOrRequestId})
    result = await runtime._get_facade().assetprobe_operation_status(taskIdOrRequestId)
    return runtime._log_tool_result("unity_assetprobe_operation_status", runtime._payload(result))


@runtime.mcp.tool(description="分页读取当次 AssetProbe 计划或执行结果；默认100项、最多500项。不重扫、不补查资产、不恢复执行。")
async def unity_assetprobe_operation_results(taskIdOrRequestId: OperationIdentity,
        offset: Annotated[StrictInt, Field(ge=0)] = 0, limit: Annotated[StrictInt, Field(ge=1, le=500)] = 100):
    args = {"taskIdOrRequestId": taskIdOrRequestId, "offset": offset, "limit": limit}
    runtime._log_tool_call("unity_assetprobe_operation_results", args)
    result = await runtime._get_facade().assetprobe_operation_results(taskIdOrRequestId, offset=offset, limit=limit)
    return runtime._log_tool_result("unity_assetprobe_operation_results", runtime._payload(result))


@runtime.mcp.tool(description="请求取消当前 AssetProbe 操作，停止后续业务。已进入的 Unity 调用不会被强制中止；接受取消不证明资源已释放。保持原任务与期限。")
async def unity_assetprobe_operation_cancel(taskIdOrRequestId: OperationIdentity):
    runtime._log_tool_call("unity_assetprobe_operation_cancel", {"taskIdOrRequestId": taskIdOrRequestId})
    result = await runtime._get_facade().assetprobe_operation_cancel(taskIdOrRequestId)
    return runtime._log_tool_result("unity_assetprobe_operation_cancel", runtime._payload(result))


@runtime.mcp.tool(description="从显式 Assets 路径、旧/新 Sprite GUID 与十进制字符串 localFileId 生成当前 domain 的只读替换计划。selectedItemIds=null选择全部，空数组选择零项；修改选择需重新预览。返回一次性 planId/token；预览不写资产。断线或失败不自动重新预览。")
async def unity_assetprobe_sprite_replace_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        source: SpriteInput, target: SpriteInput, paths: Annotated[list[StrictStr], Field(min_length=1)],
        recursive: StrictBool = True, includeInactive: StrictBool = True, includeSpriteRenderer: StrictBool = True,
        includeImage: StrictBool = True, selectedItemIds: list[StrictStr] | None = None):
    args = {"requestId": requestId, "expectedServerLifecycleId": expectedServerLifecycleId, "source": source,
        "target": target, "paths": paths, "recursive": recursive, "includeInactive": includeInactive,
        "includeSpriteRenderer": includeSpriteRenderer, "includeImage": includeImage, "selectedItemIds": selectedItemIds}
    runtime._log_tool_call("unity_assetprobe_sprite_replace_preview", args)
    result = await runtime._get_facade().assetprobe_sprite_replace_preview(requestId, expectedServerLifecycleId,
        source, target, paths, recursive=recursive, include_inactive=includeInactive,
        include_sprite_renderer=includeSpriteRenderer, include_image=includeImage, selected_item_ids=selectedItemIds)
    return runtime._log_tool_result("unity_assetprobe_sprite_replace_preview", runtime._payload(result))


@runtime.mcp.tool(description="消费有效的当前内存 planId/token 并执行一次 Sprite 替换。首错停止并保留已知结果与错误日志；保存异常可能已修改文件。禁止自动重试、补查、恢复或重新预览后重跑；由用户人工处理后完全重新开始。未知回执仅查询原 requestId。")
async def unity_assetprobe_sprite_replace_apply(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
                                               planId: OperationIdentity, token: OperationIdentity):
    args = {"requestId": requestId, "expectedServerLifecycleId": expectedServerLifecycleId, "planId": planId}
    runtime._log_tool_call("unity_assetprobe_sprite_replace_apply", args)
    result = await runtime._get_facade().assetprobe_sprite_replace_apply(requestId, expectedServerLifecycleId, planId, token)
    return runtime._log_tool_result("unity_assetprobe_sprite_replace_apply", runtime._payload(result))


for _suffix in ("operations_catalog", "operation_status", "operation_results", "operation_cancel",
                "sprite_replace_preview", "sprite_replace_apply"):
    _name = "unity_assetprobe_" + _suffix
    _starts = _suffix in {"sprite_replace_preview", "sprite_replace_apply"}
    _writes = _suffix == "sprite_replace_apply"
    register_public_tool(_name, public_handler=globals()[_name], category="assetprobe",
        idempotent=not _starts and _suffix != "operation_cancel", destructive=_writes,
        requires_write_access=_writes, play_mode_policy="blocked" if _starts else "allowed",
        required_editor_mode="edit" if _starts else "any", feature="assetprobe",
        capability_requirements=("assetProbe.protocolVersion=1",))
