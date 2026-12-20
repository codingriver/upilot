# 身份绑定的握手

从 UPilotBridge.Handshake、Readiness 追踪 Hello、session.ready、session.bootstrap 和 ACK。Server 的 WsOrchestratorServer._complete_bootstrap 将匹配工程、进程、会话的 Editor/编译事实落入 bootstrap.json 后发送 ACK，再由 Controller 确认。Unity 核对代次、请求、会话、期限与回执后经 TryCommitBridgeReady 提交。上次磁盘回执只用于历史诊断。

用 test_bridge_frame_boundaries.py、test_current_state_schema.py 和 Manager 集成夹具验证多字节分片、保存失败、迟到 ACK、域卸载及正常重连。区分完成 Hello、已写回执、已确认 Ready。后台播放时追踪[更新驱动](editor-update.md)。
