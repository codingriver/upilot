# 计划和准备

检查 FlowPlanCompiler 的 Arguments、FixtureGroups、ExecutionPolicy 与 ExecutionService 的 Validation、Occurrences、YamlImport。原生 JSON/YAML、简洁 YAML 和 C# 来源均须保留来源、行号、选择、输入和 occurrence。区分批次接纳前冻结与按 Case 延迟准备，按[准备时机](../../../../skills/upilot-flow/references/flow-prepare-design.md)处理变更。

验证重复键、选择为空、同 Case 多行、同 Step 重用、非法输出路径、动态绑定延迟和默认值。验证失败不得触发 Start、Capture 或场景写入。
