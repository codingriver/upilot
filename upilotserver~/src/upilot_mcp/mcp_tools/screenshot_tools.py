from __future__ import annotations

from ..tool_registry import register_public_tool
from .. import mcp_stdio_server as runtime

mcp = runtime.mcp
_get_facade = runtime._get_facade
_payload = runtime._payload
_log_tool_call = runtime._log_tool_call
_log_tool_result = runtime._log_tool_result

@mcp.tool(description="只读分析工程内 PNG 的矩形区域，返回尺寸、SHA256、近黑/透明像素比例及亮度/Alpha 直方图，不返回原始像素。")
async def unity_screenshot_pixel_stats(path: str, region: dict | None = None, nearBlackThreshold: int = 16, alphaThreshold: int = 8, histogramBins: int = 16):
    args = {"path": path, "region": region, "nearBlackThreshold": nearBlackThreshold, "alphaThreshold": alphaThreshold, "histogramBins": histogramBins}
    _log_tool_call("unity_screenshot_pixel_stats", args)
    r = await _get_facade().screenshot_pixel_stats(path=path, region=region, near_black_threshold=nearBlackThreshold, alpha_threshold=alphaThreshold, histogram_bins=histogramBins)
    return _log_tool_result("unity_screenshot_pixel_stats", _payload(r))

@mcp.tool(description="只读比较工程内两张同尺寸 PNG，返回差异像素比例、平均通道差与指定区域近黑比例变化，不返回原始像素。")
async def unity_screenshot_compare(baselinePath: str, candidatePath: str, region: dict | None = None, channelTolerance: int = 0, nearBlackThreshold: int = 16):
    args = {"baselinePath": baselinePath, "candidatePath": candidatePath, "region": region, "channelTolerance": channelTolerance, "nearBlackThreshold": nearBlackThreshold}
    _log_tool_call("unity_screenshot_compare", args)
    r = await _get_facade().screenshot_compare(baseline_path=baselinePath, candidate_path=candidatePath, region=region, channel_tolerance=channelTolerance, near_black_threshold=nearBlackThreshold)
    return _log_tool_result("unity_screenshot_compare", _payload(r))

for _name, _value in list(globals().items()):
    if not callable(_value) or not _name.startswith("unity_"):
        continue
    register_public_tool(
        _name,
        public_handler=_value,
        destructive=False,
        idempotent=True,
        play_mode_policy="allowed",
        feature="core",
    )
