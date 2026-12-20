# 如何选内置 Flow Step

“有什么现成 Step”“做一次点击、断言或采样是否要写 C#”先查这里。只查选型或写计划，不 Start，不切换模式，不申请 Hook。

1. 离线用[按用途的内置索引](builtin-step-index.md)找候选 ID。它不含项目自定义 Step，也不是当前平台的支持清单。
2. 连接后核对项目身份，用 `unity_automation_tests_catalog`（C# 客户端：`FlowClient.CatalogJson()`）在 `steps` 中按精确 `stepId` 查 `metadata.argumentSchema/inputSchema/outputSchema`、`allowedModes`、`requirements` 和 `focus`。MCP 目录还返回 `availability` 和原因；`EligibleForPreflight` 不是安装或执行凭证。`unity_tools_find` 找的是 MCP 工具，不是 Step。
3. 优先复用已有动作及独立业务回读。Editor UITK、IMGUI、菜单和 PlayMode UI 使用不同驱动；查看[焦点矩阵](flow-focus-matrix.md)或[运行时 UI](flow-runtime-ui.md)，不要一律抢焦点。修改或删除资源前核对所有权；方法计数与计时走[Case 追踪](scoped-tracing.md)。
4. 内置不能表达时先查项目已批准的 Step，再考虑[编写可复用 Step](flow-step-authoring.md)。缺少可选后端、当前模式不符或权限不足，不是绕过准入或新增另一个执行器的理由。
5. “只校验计划”：用 `unity_flow_validate` 检查实际来源和选中的测试项，报告错误或动态绑定待检查项，然后结束。确实要求运行才按[执行契约](automation-steps.md)提交完整计划，观察原运行 ID。
