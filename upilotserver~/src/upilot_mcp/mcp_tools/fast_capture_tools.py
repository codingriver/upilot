from __future__ import annotations
from typing import Annotated, Any
from pydantic import BaseModel, BeforeValidator, ConfigDict, StrictBool, StrictInt, StrictStr, WithJsonSchema
from .. import mcp_stdio_server as runtime
from ..tool_registry import register_public_tool
from .snapshot_tools import _SnapshotTargetInput

class _Region(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)
    x: StrictInt
    y: StrictInt
    width: StrictInt
    height: StrictInt

_RegionInput = Annotated[dict[str, Any], BeforeValidator(lambda value: _Region.model_validate(value).model_dump()), WithJsonSchema(_Region.model_json_schema())]

@runtime.mcp.tool(description="轻量截图并保存。立即返回预留 outputPaths 和 Task ID；路径不证明已保存。通过 unity_task_status 等待完整图片，unity_task_cancel 取消原任务。默认 Logs/UPilot/Snapshot、本机时区毫秒命名；忙碌/路径占用直接返回，无排队、覆盖、重试或去重。相机清单由调用方指定；includeDepth 每相机输出四张。")
async def unity_fast_capture(targets: list[_SnapshotTargetInput], outputFilePath: StrictStr = "",
                             outputDirectory: StrictStr = "", region: _RegionInput | None = None,
                             includeDepth: StrictBool = False):
    args = dict(targets=targets, outputFilePath=outputFilePath, outputDirectory=outputDirectory, region=region, includeDepth=includeDepth)
    runtime._log_tool_call("unity_fast_capture", args)
    result = await runtime._get_facade().fast_capture(targets, output_file_path=outputFilePath,
        output_directory=outputDirectory, region=region, include_depth=includeDepth)
    return runtime._log_tool_result("unity_fast_capture", runtime._payload(result))

register_public_tool("unity_fast_capture", public_handler=unity_fast_capture, category="snapshot",
                     idempotent=False, play_mode_policy="allowed", feature="core")
