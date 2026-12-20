---
name: upilot-server-development
description: 开发、修复和审查 UPilot 仓库 upilotserver~ 下的 Python MCP Server，覆盖源码运行与联调、工具路由、Bridge 重连与握手、派发、WriteBatch、日志与状态落盘。运行现场诊断用 upilot-diagnostics，安装和部署配置用 upilot-setup。
---

# UPilot Server 开发与维护

本技能中的源码路径相对于仓库根。开发约束见 [AGENTS.md](../../../AGENTS.md)。

修改任何 Server 代码前，包括临时诊断、脚本和测试，先核对开发文档中的预期行为、适用条件和验收标准。按文档与用户已明确的决定做最小实现。发现文档缺口时记入功能对应的 TODO，仅暂缓依赖用户决定的部分。实现和测试均不自行补全未定义行为。交付时列出实际问题、验证结果及待决 TODO，或说明“本次未发现问题”。具体要求见[仓库代码变更规则](../../../AGENTS.md#所有代码变更必须以开发文档为依据)。

准备 Python 环境、从源码启动 Server、核对 HTTP 与 Bridge 端口或排查本地连接时，查阅[源码运行与联调](references/source-development.md)。修改反射或 C# 工具时，按其中的[执行工具契约](references/source-development.md#执行工具契约)核对公开参数、内部派发和定向测试。

## 按变更选择契约

- 新工具或参数变动先读[工具开发](references/tool-development.md)、[注册与代理](references/tool-registry.md)和[传输类型](references/wire-contracts.md)。写入同时读[权限](references/permissions.md)。
- 连接、派发、重连和耗时路径使用[Bridge 协议](references/bridge-protocol.md)、[异步性能](references/async-performance.md)。
- 任务、停止和恢复参照[任务与操作](references/task-and-operation.md)、[队列维护](references/queue-maintenance.md)。
- Flow 入口查[Server 职责](references/flow-server.md)。包升级查[协议和历史记录](references/update-protocol.md)。

## 路由、连接与工作所有权

- 从 `upilotserver~/src/upilot_mcp/mcp_tools/` 的公开工具名沿 `tool_facade.py` 进入 `domain/`。需要 Unity 执行的动作再追到 `dispatcher.py` 和对应的 Bridge 处理器。
- `server.py` 将连接状态交给 `connection/controller.py` 的 `BridgeConnectionController`。普通重连和 Domain Reload 保留同一 Server 的任务、原始截止时间和派发边界。已发送的写操作若回执未知，查询原生运行或产物。只有协议明确允许的只读查询才可在重载后重发。
- 新 Server 从空队列开始。Task、通用 Operation、WriteBatch、编译轮次、Hang Capture ID、Console 关联边界和只读附件由本进程持有。旧 Server ID 查询返回对应的 `*_NOT_FOUND` 或证据不可用。跨重启排查使用已有的 Unity `runGuid`、Flow 运行 ID、Capture `sessionId`、报告路径或日志。缺少记录时，动作结果和资源释放情况均未知。
- 写批在 `state_store.py` 登记。同一进程在 PlayMode、暂停或模式切换期间保留授权及原 600 秒期限。恢复权威 EditMode 后由原流程派发。每轮在首次 Refresh 前锁定成员，按 Unity 的真实所有者、编译请求和验证终态关联结果。
- 手动 Console Capture 使用 `requestKey` 时，按首次调用前读到的 `unity_mcp_status.bootstrapReceipt.serverLifecycleId` 传入 `expectedServerLifecycleId`。重试沿用原值。同键并发、结果未知和跨生命周期重试在新的采集派发前处理。按原生 `sessionId` 核对原会话。所有者令牌只在首次成功启动时返回。

## 日志与状态落盘

以下路径以已确认的 Unity 工程根目录为准。复用 [output_paths.py](../../../upilotserver~/src/upilot_mcp/output_paths.py) 和相应业务写入入口。

| 用途 | 路径和写入时机 |
|---|---|
| 握手回执 | `.upilot/temp/server/bootstrap.json` 是该目录唯一正式文件。保存匹配握手的身份、Editor 快照和编译诊断，使用同目录固定的 `bootstrap.json.tmp` 原子替换，成功后才发送 ACK。上次握手仅供离线观察。 |
| 日常诊断 | Unity 启动参数 `--log-file` 使用逻辑路径 `Logs/UPilot/mcp-server.log`，实际按日期追加到 `mcp-server-YYYY-MM-DD.log`。配置了专用日志的工具在 `Logs/UPilot/McpCalls/` 按 `callId` 关联开始、结束、参数、结果或异常及耗时。任务或请求 ID 可作日志字段，心跳和无变化轮询不逐次写。 |
| Unity 和业务产物 | Editor 快照由 Unity 写入 `.upilot/temp/EditorExecutionState.json`，编译里程碑和已读回的错误证据位于 `.upilot/temp/state/CompileErrors.json`。测试、Flow、Capture 和显式清理备份沿用各自所有者与目录。详见[证据保留说明](../../../skills/upilot-diagnostics/references/evidence-retention.md)。 |

普通请求、任务、写批、派发意图、幂等键和进度只存内存。禁止为其追加恢复日志、SQLite、按 ID 分文件或定时快照，禁止在 `Library/UPilot/` 或其他目录另建同类归档。旧 `recovery.jsonl`、旧 SQLite 及其 WAL 原样留存，启动和查询均忽略。运行日志只供诊断，不能从中重建队列、确认写操作或接管资源。

每日日志追加完整条目，按工程配置 `outputs.retentionDays` 保留本地自然日，默认 3 天（含今天），范围 1–365。写入器在首次写入、跨日或保留天数变化后的下一次写入清理自己的过期日志。文件写入或清理失败时向 stderr 报告原异常。任务自行释放 `Logs/UPilot/Workspaces/` 下的工作区。受管报告仅在写入器登记完成后参与过期清理，仍被引用的附件和释放未核验的资源继续保留。

## 定向验证

在 `upilotserver~/` 运行相关 pytest。存储边界选 `tests/test_current_state_schema.py`。该文件验证旧库和日志不会被打开、同进程重连保留原期限、新进程旧 ID 失效、未知 Capture 启动不重派、握手失败不发布。共享编译选 `tests/test_write_batch_rounds.py`，真实 WebSocket 与模拟 Bridge 对端的握手选 `tests/test_bridge_frame_boundaries.py`。无写批编译的验收客户端 `upilotserver~/scripts/p1_compile_empty_identity.py` 使用实际观察到的起点和 Unity 持久化里程碑。缺少起点或阶段时保留缺证结果。其他模块见[验证映射](../upilot-acceptance/references/validation-map.md)。

需要部署验证时按[规范工程验收流程](../upilot-acceptance/references/acceptance.md)确认精确工程和运行进程。重启前后查询同一受控任务或写批，核对新握手的 Server 身份，再比较旧文件的 SHA256 和修改时间。区分新工程零创建与旧工程原文件未变。
