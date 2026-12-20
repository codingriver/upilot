# 协调升级与交接

核对 [UPilotUpdateService.Mcp](../../../../Editor/Core/UPilotUpdateService.Mcp.cs) 与 [Server 读取契约](../../upilot-server-development/references/update-protocol.md)。MCP 入口只接受已配置的官方 HTTPS Git 稳定 tag。要求工程写权限、精确工程/PID/Bridge 身份、稳定 EditMode 和完整空闲清单。冻结目标版本、提交与锁摘要，核对发布通道、包与服务同版、锁字节数和 SHA-256。旧独立服务用户通过 UPM 迁移并保留旧配置备份。

[更新记录](../../../../Editor/Core/UPilotMcpUpdateService.cs)由 SessionState 和现有包交接持有执行事实，磁盘是有序的只读投影。先准备目标环境，保留原 operation、stop/start、UPM 派发回执和原期限。域重载后核对目标 Git 身份、解释器绑定、Manager Ready 和匹配 bootstrap。取消只阻止尚未派发的工作。测试相同 ID 参数冲突、同版本、损坏锁、断线和迟到回调。对真实升级分别验收 v2 到 v2、EXE 迁移、离线与多项目隔离，源码工程测试不能代替正式 tag 升级。
