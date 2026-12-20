# 更新记录的跨版本读取

按[升级与交接](../../upilot-runtime-development/references/package-update.md)核对 Unity 的 UPilotMcpUpdateRecord、[Python 读者](../../../../upilotserver~/src/upilot_mcp/package_update.py)、status_tools 的 capability_requirements 和发布清单。当前 upilotUpdateProtocolVersion 为 2，独立于记录 schemaVersion 1 和通信协议。旧 v1 仅接受历史终态。活动旧记录、未知版本、非整数版本、重复字段、链接、损坏、身份或路径冲突均保留拒绝语义。

[观察逻辑](../../../../upilotserver~/src/upilot_mcp/domain/update_service.py)对终态返回 historical_record；无可核验进程时为 current_process_unverified；活动记录按 PID 和创建时间匹配与否分别为 current_process_verified、historical_unknown。test_package_update.py 覆盖读取和能力声明。更新由 Unity 负责，Server 只读原 ID 和观测状态。缺失记录保留未知，禁止补发。用隔离目录构造 Unity 格式的 v2 活动和终态、v1 历史和活动、损坏记录；验证同 ID 参数冲突、跨进程观察、公开能力与现行写入版本一致。
