# UPilot Flow 测试入口

基础 Flow 内置，不以旧的 `UPILOT_ENABLE_FLOW` 开关、Unity 6 或安装所有可选 Provider 为前提。

- [选择已有 Step](skills/upilot-flow/references/builtin-steps.md)：离线按用途查找，连接后用 `unity_automation_tests_catalog` 核对本项目的声明和限制。
- [校验、运行与证据](skills/upilot-flow/references/automation-steps.md)：`unity_flow_validate` 只做来源预检；需要执行时由唯一执行器处理完整计划。未运行或缺失证据不能算通过。
- [Case 的追踪与方法计时](skills/upilot-flow/references/scoped-tracing.md)：区别既有事件、独立计数和计时报告。
- [可选 Provider 和来源](skills/upilot-flow/references/flow.md)：检查实际环境，不为通过预检擅自启用 Provider。
