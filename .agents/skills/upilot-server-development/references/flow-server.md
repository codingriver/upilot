# Flow 入口

对照 mcp_tools/flow_tools、flow_native_yaml、flow_plan、flow_deadline、flow_ci 与 flow_artifacts。校验使用完整计划和明确选择，返回延迟绑定，不启动业务。Server 负责输入、准入、派发及原身份观察，执行、检查点和业务清理由 [Flow](../../upilot-flow-development/SKILL.md) 持有。

区分当前进度、原 Operation、历史 Journal 与已导出报告。检查重复 Start、错误选择、取消、暂停、重置和报告期限传输。选 test_flow_busy_intent.py、test_flow_report_budget_wire.py、test_flow_hard_reset.py 和 test_flow_ci.py 的直接相关项。

## CI 观察回执

遵循[连接中断后的原身份观察](../../upilot-acceptance/references/acceptance.md#observe-work-after-a-connection-loss)。`flow_ci` 的 CLI 通过显式 `--resume` 复用 Python 客户端的原身份观察。核对原工程、完整 job、验证回执、Start 返回的 Operation 和已知 Run 身份，沿用首次提交时的观察截止时间。无原 Operation 身份时保留不确定结果。恢复分支不提交、不取消、不延长原期限。

每次 CLI 调用使用独立输出目录。连接或外层任务组异常不能用最小错误对象覆盖现有回执。原子替换失败时保留原文件和已完整写出的 `ci-result.tmp`，允许明确指定后者继续观察。文件落盘中断、已发出但未收到 Start 响应、身份不一致和期限到期均按未核验结果处理。用 `tests/test_flow_ci.py` 检查错误证据、原身份与截止时间、Start 次数和恢复后的产物校验。
