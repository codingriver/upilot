# 新增或变更工具

从 [mcp_tools](../../../../upilotserver~/src/upilot_mcp/mcp_tools) 找同类入口。沿公开签名、描述、Schema、register_public_tool、Facade、domain 服务到 dispatcher 与 Unity CommandRouter，最后核对真实 DTO 和错误。纯 Server 工具终止于本进程，插件通过 editor_plugin_common.plugin_tool 生成入口。禁止只增加代理别名或重复执行器。

核对[注册](tool-registry.md)、[身份与副作用](permissions.md)、[字段](wire-contracts.md)。验证直调和代理对缺参、空值、非法类型、未授权和能力缺失的结果，再核对实际处理器和错误证据。更新使用 Skill 和 test_skill_tool_examples.py 涉及的示例，注册后的在线验证单独报告。
