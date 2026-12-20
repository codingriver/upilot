from __future__ import annotations

from ..tool_registry import register_public_tool
from .. import mcp_stdio_server as runtime

mcp = runtime.mcp
_get_facade = runtime._get_facade
_payload = runtime._payload
_log_tool_result = runtime._log_tool_result

@mcp.tool(description="只读校验原生 FlowPlan JSON/YAML：语法、结构、Step Schema、所选数据行的有效参数和业务约束。request 包含 sourceFormat=json|yaml，以及 sourcePath 或 sourceText；可选 selectionIds，省略表示全部，空数组非法。返回诊断和动态输出绑定待检查项；不启动执行。")
async def unity_flow_validate(request: dict):
    return _log_tool_result("unity_flow_validate", _payload(await _get_facade().flow_validate(request=request)))

@mcp.tool(description="只读导入 Flow YAML：原生 FlowPlan 使用 yaml-import/3，简洁 UI YAML 批次使用 yaml-import/4。精确冻结来源并返回完整计划；通过 Operation 验证和启动。")
async def unity_flow_yaml_import(request: dict):
    return _log_tool_result("unity_flow_yaml_import", _payload(await _get_facade().flow_yaml_import(request=request)))


@mcp.tool(description="控制原始 Flow run：Pause、Resume、SingleStep。必须携带原 operationId、runId 和唯一 commandId；取消使用 unity_operation_cancel。")
async def unity_flow_control(operationId: str, runId: str, commandId: str, command: str):
    return _log_tool_result("unity_flow_control", _payload(await _get_facade().flow_control(
        operation_id=operationId, run_id=runId, command_id=commandId, command=command)))

@mcp.tool(description="只读查询本项目当前 Flow：Runner/MCP/C# 的批次、用例和实际 Step 进度、暂停状态、诊断中心（责任归属与故障）和原重置目标。batchId/runId 可选且必须匹配当前保留快照；不搜索历史、不启动或修复执行器。detailLevel=summary|full；动态 Step 总数以 totalKnown 为准。")
async def unity_flow_status(batchId: str = "", runId: str = "", detailLevel: str = "summary"):
    return _log_tool_result("unity_flow_status", _payload(await _get_facade().flow_status(
        batch_id=batchId, run_id=runId, detail_level=detailLevel)))


@mcp.tool(description="显式重置本项目全部 Flow，与 Runner 强制停止/重置执行器故障共用实现。expected 必须原样携带 unity_flow_status 返回的 resetTarget，reason 必填。跳过业务 Finally/Cleanup，不回滚修改、不重启服务或 Unity；不能抢占同步代码。返回撤销、技术释放错误与执行器初始化状态；不自动重试。")
async def unity_flow_reset(expected: dict, reason: str):
    return _log_tool_result("unity_flow_reset", _payload(await _get_facade().flow_reset(expected=expected, reason=reason)))


for _name in ("unity_flow_validate", "unity_flow_yaml_import", "unity_flow_control"):
    register_public_tool(_name, public_handler=globals()[_name], destructive=_name == "unity_flow_control",
        idempotent=_name != "unity_flow_control", feature="core")

for _name in ("unity_flow_status", "unity_flow_reset"):
    register_public_tool(_name, public_handler=globals()[_name], destructive=_name == "unity_flow_reset",
        idempotent=_name == "unity_flow_status", feature="core")
