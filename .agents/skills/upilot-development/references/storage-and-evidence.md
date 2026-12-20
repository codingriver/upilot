# 状态和产物

对照 [Unity 路径](../../../../Editor/Outputs/UPilotOutputPaths.cs) 与 [Server 路径](../../../../upilotserver~/src/upilot_mcp/output_paths.py)。按写入者区分工程状态、Server 内存队列、Unity 业务检查点、日志、报告、基线和备份。旧路径与新路径冲突时沿用原有保留或拒绝逻辑。核对临时文件、原子替换、读者共享方式与读回。

测试 TestRuns 并发读、写入中断、附件仍被引用、清理未核验和损坏清单。登记完成后按[留存策略](../../../../skills/upilot-diagnostics/references/evidence-retention.md)处理，未知归属保留。FastCapture 的路径只是预留，等原 Task 结束核验输出。严格 Snapshot 查[暂停与证据](../../upilot-plugin-development/references/frame-debugger.md)。

## 截图与任务归属

[FastCapture 服务](../../../../upilotserver~/src/upilot_mcp/domain/fast_capture_service.py)受理 1–16 个显式目标，深度仅适用相机。对照[公开入口](../../../../upilotserver~/src/upilot_mcp/mcp_tools/fast_capture_tools.py)和 Unity 执行端核对 region、路径冲突、忙碌拒绝、各相机颜色和深度产物。保留 Task、captureId 和 serviceLifecycleId。观察窗口与原执行截止时间分开。分别验 terminal、saved、文件内容和 cleanupSucceeded。Flow 已持有截图时沿父任务观察，不另发一次截图。

用 [FastCapture 回归](../../../../upilotserver~/tests/test_fast_capture.py)和 [Snapshot 回归](../../../../upilotserver~/tests/test_snapshot_tools.py)区分预留、实际输出与严格证据。覆盖取消、失联、目录占用、迟到结果、可选附件失败和后续资源可用性。

## 域卸载期间的输出维护

每轮后台过期扫描持有独立取消令牌。程序集重载或退出时停止调度并取消当前轮，主线程不阻塞。读取记录、遍历目标和删除前检查取消，未完成记录留待下轮核验。当前令牌的取消和卸载期间的线程中止不得记作清理成功或重复上报。保留真实清单损坏、I/O 失败及预算耗尽的独立结果。
