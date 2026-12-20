# 持久化与重载

从 FlowExecutionJournal、CheckpointFileStore、CheckpointRuntimeValidator 和宿主恢复入口核对 run、Case、occurrence、提交序号、阶段和冻结参数。记录写入意图、写入者确实结束、内容已验证是三种证据。读取端保留缺失和冲突，不以文件存在或等待结束推定成功。

复核写入中换域、旧写入者迟到、重复意图和损坏检查点。遇 FLOW_V2_WRITER_TERMINATION_UNVERIFIED 保留最后确认序号，另查事件接收器、Finally 与释放。未知副作用不得重放。恢复策略的待决范围见根 TODO 的“脚本域重载期间的写入中断与恢复”。
