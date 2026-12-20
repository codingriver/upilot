# 注册与代理

[tool_registry.py](../../../../upilotserver~/src/upilot_mcp/tool_registry.py) 的 ToolDescriptor 描述名称、分类、feature、写入判定、模式、幂等和 destructive。代理解析真实叶操作，保留已有兼容别名范围。Schema 清理只去显示注释，保留名为 title 的业务字段、默认值和嵌套校验。变更工具集合或语义时评估 REGISTRY_VERSION。

从正式 ToolManager 比对完整工具集合与 REGISTRY，再对照[模块能力视图](../../upilot-runtime-development/references/module-capabilities.md)。注册、启用、支持与可调用分别验证。选 test_tool_inventory.py、test_v02_contracts.py、test_mcp_tool_contract_repairs.py 检查动态注册、顺序、公开参数与代理一致性。
