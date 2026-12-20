# 失联与挂起

先记录工程、进程、原服务 lifetime、运行 ID、最后确认的副作用与未验证资源。按[连接中断](acceptance.md#observe-work-after-a-connection-loss)区分重连和进程替换。诊断播放或暂停现场先保存模式与事件，避免默认就绪调用切换模式。

主线程停止推进时按[Hang 诊断](../../../../skills/upilot-diagnostics/references/diagnostics.md#hang-diagnostics)核实原任务与进程。恢复受原任务授权和场景策略约束。保留缺证、迟到结果及实际资源占用，禁止以重发动作补证。
