# 跨端变更追踪

从 [MCP 定义](../../../../upilotserver~/src/upilot_mcp/mcp_tools) 的公开名对照[注册代理](../../upilot-server-development/references/tool-registry.md)、Facade、domain、dispatcher、UPilotCommandRouter 和实际服务。检查请求来源、精确工程、生命周期及会话、原 ID、准入、总期限和派发次数。回程核对[值类型](../../upilot-server-development/references/wire-contracts.md)、错误码、原异常、清理和证据。

按查询、预览、校验、提交、取消、清理或恢复分别验证副作用。对照旧客户端与旧磁盘记录，协议字段和序列化版本独立演进。测试包括缺字段、旧身份、拒绝、重复调用、断线和迟到回执。只测注册不能证明真实 Unity 返回值。
