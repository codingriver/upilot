# UPilot 单帧渲染诊断与运行时修改

Windows Unity 2022.3 和 Unity 6 的本地 Editor。修改、回读、稳定画面、抓帧、截图、释放，再独立采样。

## UP-01 · 运行时组件写入

保留 unity_component_modify 参数。按主线程权威稳定状态选择写入。编辑态保留现有 Undo 和场景标脏，运行及暂停只允许 Application.IsPlaying 确认的非持久场景实例，禁止资产、Prefab 编辑环境、模式切换。所有属性先预检，值全相同时保持明确失败。运行态以 ApplyModifiedPropertiesWithoutUndo 一次提交，不标脏、不保存、不带回编辑态。重新建立 SerializedObject 回读后报告 executionMode、runtimeOnly、persisted（是否已保存到磁盘）、readbackVerified、modifiedCount 和实际 changes。失败保留原异常及阶段，以 not_executed、applied、partial 或 unknown 区分写入，结果不明时标明可能的副作用，不自动重派。测试合法与非法混合、枚举、多组件、无变化、提交后异常、退出还原和编辑态 Undo。

## UP-02 · Snapshot 暂停态

复现暂停的浮动 Frame Debugger 窗口截图，区分窗口重绘、原生取像、异步写入、哈希和清理。固定从接受起 10 秒执行期限，waitMs 仅控制观察。编辑器更新驱动异步恢复，不依赖新 Player 帧。主线程执行 Unity API，后台处理普通文件。取消传递给原任务，清理后为 cancelled，期限耗尽记录 SNAPSHOT_TIMEOUT。不能抢占的工作如实标记清理状态，迟到结果不得覆盖终态。保持精确窗口身份、可信像素、无桌面降级、哈希、现有 Flow 期限和重载边界。验证正常窗口、暂停、后台、窗口销毁、取消、超时及后续 GameView 可用性。

## UP-03 · Frame Debugger

Rendering Diagnostics 可选插件新增 rendering.frameDebugger.start/status/events/select/details/stop，MCP 名称 unity_frame_debugger_ 加动作。扩展 unity_rendering_capabilities。Unity 端封装版本探测、窗口和事件操作，Server 只校验、鉴权及单次派发。requestId 为 UUID，启动绑定 Server 生命周期。单会话默认 120 秒，上限 600 秒，不续期，不接管用户调试器。只对当前本地 Editor 操作。保存原暂停状态、窗口和资源所有权，冲突时停止操作并报告未验证清理。重载不得重派。允许通过返回的窗口身份发起严格 Snapshot。与 Profiler 实验分开执行。

抓取稳定事件表后冻结，查询按事件类型和路径过滤，默认 100、最大 500 行，续页绑定快照和 queryKey。事件下标从 0 开始，选择后等待真实选择更新，详情仅在选择一致且 Unity 返回有效数据时提供顶点、索引、绘制次数、Shader。禁止用未验证值填充缺失详情。支持主动停止、超时和禁用清理。验收分页、过期身份、用户已有调试器、启动失败、无详情和结束还原。

## 验收

按已选工程分别复核身份和定向编译、测试。原工程 200 支箭头 Still 三组 Overlay Mesh 参考值依次为 1、1、200，末条顶点/索引依次为 800/1200、800/1200、4/6。保存截图、事件数据与清理回执，跨环境差异如实记录。所有 Unity 操作经 UPilot，业务复验仅用标准工具。

### 规范工程独立对照

需要隔离复现时，双版本测试包内使用独立的 FrameDebuggerHudFixture。只通过 MCP 在播放时创建临时对象并添加组件，不保存场景。使用相同的 10×20 排列、单张程序生成的箭头贴图、双色和三个绘制模式，切换 drawing 后按同一流程验证 UI 绘制、详情和截图。和原工程的复验分别报告。事件筛选不硬编码 Built-in 和 URP 的父路径。验证运行时写入和暂停截图后退出播放，回读场景及临时对象。

抓帧前可显式调用 unity_editor_focus。后台捕获无法形成事件表时保持原会话期限，操作方可主动停止。运行中仅在原窗口和所有权仍匹配时清理，用户切换选择后禁止读取不匹配的事件详情。选择和状态回执在主线程冻结，避免跟随后续 UI 变化。

公开六个命令的顺序和身份字段见[渲染诊断](../../../../skills/upilot-diagnostics/references/rendering-diagnostics.md)。选择非末尾事件验证详情绑定。覆盖 test_editor_plugins.py、test_snapshot_tools.py 和共享测试包 RenderingDiagnostics 夹具。
