# 期限及失败路径

从 DeadlineSnapshot 和原始接纳记录追踪 Step、Case、Suite、Finally 以及报告预算。按[根规则](../../../../AGENTS.md#step-executor-implementation)处理 Normal 清理超时、Finally 首次硬失败及其剩余项目。业务冻结后只允许在现有清理期限内释放自有 Capture、Snapshot、Gizmos。期限耗尽后不再派发资源变更。新接纳计划使用冻结的项目报告预算，历史计划保留 60 秒收尾约定。

分别验证已提交阶段内到期、轮询间到期、清理前失败与清理中到期。保留原始错误、原期限、跳过恢复和未确认清理，分类差异待根待办决定。
