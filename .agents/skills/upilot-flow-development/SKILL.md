---
name: upilot-flow-development
description: 在 UPilot 仓库维护 Flow 编译器、执行器、Checkpoint、Runner、内置 Step、运行时手势和 Provider。编写或运行项目 Case 时使用 upilot-flow。
---

# UPilot Flow 内核开发

从[根执行规则](../../../AGENTS.md#step-executor-implementation)和[架构](references/architecture.md)确定本次变更的所有者。按任务读取对应契约。

| 工作 | 资料 |
|---|---|
| 来源、准备和参数 | [编译](references/plan-compilation.md)、[对象上下文](references/object-step.md) |
| 执行、取消、跨域恢复 | [执行器](references/executor.md)、[期限](references/deadlines.md)、[写入与恢复](references/checkpoint-journal.md) |
| Runner 扫描、刷新、旧缓存、选择与结果 | [界面及控制](references/runner.md)、[来源验收](../upilot-acceptance/references/flow-acceptance.md)、[报告](references/reports-and-evidence.md) |
| 新增或修改 Step | [开发步骤](references/step-development.md)、[目录维护](references/catalog-maintenance.md) |
| 交互与 UI | [Provider](references/providers.md)、[运行时手势](references/runtime-ui.md)、[焦点](references/focus-and-input.md) |
| 夹具、性能 | [资源和恢复](references/fixtures.md)、[执行成本](references/execution-cost.md) |

用[仓库验收](../upilot-acceptance/SKILL.md)核实生产声明、实际编译和业务效果。
