# Case 内的事件、调用次数与方法耗时

| 要回答的问题 | 用什么 | 不要用什么替代 |
| --- | --- | --- |
| 已有全局计数和事件是什么？ | `upilot.tracer_status`（count/droppedCount/failureCount）、`upilot.tracer_events`（最近最多 256 条，count/eventsJson），均不安装、不消费 | 不能把共享缓冲区当作本 Case 的调用证据 |
| 真实业务动作是否进入过指定方法？ | `upilot.tracer_install` → 业务动作 → `upilot.tracer_uninstall`，看 hitCount | 不开全局开关，不把命中数当作耗时 |
| 真实调用花了多久？ | `upilot.method_profiler_install` → 业务动作 → `upilot.method_profiler_uninstall`，收集 reportArtifactId | 不用两个 Step 的时间差、帧统计或命中数推算 |

[原生 JSON 示例](../assets/flow-authoring/scoped-observations.flow.json)包含三个独立测试项。`existing` 只观察；`zero` 是无业务动作的零命中对照；`timing` 的 `Example.ListWindow` 是占位目标，观察窗口不是工作负载。换成项目 `Assets` 中真实的程序集限定类型、方法和精确重载，把等待换成被测业务动作；不要调用被测方法来“证明安装”。只校验指定测试项不启动任何会话。

**计数。** 安装的 `target` 可以是有独立精确绑定的点位 ID 或精确托管成员 key。安装前用 `FlowTraceTargets.ValidateTarget` 检查；不能用未来 Step 的输出决定目标。原安装发布 `sessionId`、`installedMethodCount`，卸载仅绑定同一 Case 中原安装的 `/sessionId`。`released=true` 且 `coverage=Complete` 才能解释 `hitCount=0` 为本窗口内未观察到调用；多个入口的总命中不是独立请求数。

**耗时。** `methods` 为 1–8 个唯一 id 的同步方法（含精确 `parameterTypeNames`）；默认 `maxSamples=2048`，上限 8192。用原 `sessionId` 卸载，分别核验 `released`、`samplingStatus`、`sampleCount` 和 `reportArtifactId`。报告为实际调用的经过时间，不是 CPU 自耗时；解释 P95 时说明根调用/每次调用的口径，不叠加父子方法。`NoHits` 没有耗时值，`Truncated`、`Partial`、`Interrupted` 不作为完整覆盖。先区分采样状态和探针是否已释放，再读原报告，不为导出而重跑。

**准入与释放。** 两类临时会话均需要可用的 Tracer 后端、稳定 EditMode、Windows x64 Mono Editor 和有效写权限。目录能看到 ID 不等于目标可安装；未加载、目标不支持、被其他会话占用时报告真实原因，不抢占、不改全局配置。显式卸载放在正常路径以发布结果；失败、取消或漏写卸载时由原执行器按原预算清理。不要再在 Finally 双重卸载，跨域不重新安装，未知释放不报成功。查/改全局点位与现有事件用 `upilot-tracer`；独立帧/Recorder 采集用 `upilot-diagnostics`。
