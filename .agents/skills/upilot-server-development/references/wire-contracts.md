# 传输类型和序列化

按 [wire_ids.py](../../../../upilotserver~/src/upilot_mcp/wire_ids.py) 处理指定对象 ID 键和数组，UInt64 超过 JavaScript 安全整数上限时用十进制字符串，拒绝布尔、负数和越界。区分实例、持久资产 GUID/localFileId、场景句柄和运行身份。Unity 侧见[版本约定](../../upilot-development/references/unity-compatibility.md)。

逐层核对未提供、显式 null、空列表、0 和 false。需要区分用户提交字段的 DTO 保留 exclude_unset 意义。以 AssetProbe 的 selectedItemIds 和嵌套分页结果为反例，核对公开 Pydantic、内部字典、Unity WireJson 和实际 Bridge 返回体。
