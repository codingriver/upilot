# 写入关联和编译

以[编译阶段与轮次](../../../../AGENTS.md#compile-and-writebatch-implementation)为依据，从 UPilotCompileService.Evidence、UStatusService 和 CompileErrors.json 追至 Server compile_driver、state_store、domain/compile_service。分开核对批次登记时间、轮次冻结成员、真实编译 owner、请求 ID、原期限和可验证的终态。检查 compiler_finished 后验证尚未完成及新域回连后的快照顺序。

选择 test_write_batch_rounds.py 和 test_editor_execution_state_v2.py，覆盖首次 Refresh 后迟到登记、owner 取消、PlayMode 延迟、编译中排队、普通重连与进程更换。历史无成员记录按原单批次规则验证。真实验收见[编译核对](../../upilot-acceptance/references/unity-compile.md)。
