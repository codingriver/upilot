# 唯一执行器

在 FlowStepExecutor 和 FlowExecutionService 的接纳、继续执行、Cancel 与 Cleanup 入口标出每个副作用的提交点。执行前核验新鲜 Editor 事实、准入、原 Ticket 与资源身份。Execute 每个 occurrence 最多一次，Poll 仅观察，阶段动作在已授权提交后执行。模式切换由计划显式声明。

用计数接收器验证重复轮询、取消与完成竞争、失效授权和换域后的调用次数。区分正常取消、允许 Skip、硬失败与资源释放失败。失败路径遵循[清理预算](deadlines.md)。

反向测试按[日志分级](../../upilot-development/references/logging.md#flow-反向测试)在首个诊断入口同步判断业务错误码，无缓存、计时或补打。命中只说明该次 Step 返回了声明的错误，后续清理与 [Case 归档判定](reports-and-evidence.md)继续检查全部原始事实。
