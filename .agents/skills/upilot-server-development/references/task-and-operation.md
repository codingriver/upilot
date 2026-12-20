# Task 与 Operation

从 [task_service](../../../../upilotserver~/src/upilot_mcp/domain/task_service.py) 追到 state_store 和 operation_context。区别 taskId、operationId、commandId、原生 runGuid 与持久业务产物。新 Server 不重建旧任务。保留首次请求来源、生命周期、截止时间和派发回执。代理重试只允许已识别、幂等且非破坏性的叶操作。

检查重复取消、等待窗口耗尽、原生作业迟到、旧 ID、附件声明与路径范围。用 test_operation_cancel_dispatch.py、test_operation_artifact_contract.py 和 test_current_state_schema.py 验证。原生 Flow 交唯一执行器，禁用的通用编排路径保持禁用。
