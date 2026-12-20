# 后台 PlayMode 的 Bridge 异步恢复

检查 [EditorUpdateTask](../../../../Editor/Core/EditorUpdateTask.cs)、Bridge.Readiness 和 Manager.ProcessEffects 的内外层等待。沿用[主线程规则](../../upilot-development/references/async-testing.md)。

## 开发约定

- EditorApplication.update 仍在推进时，Bridge 的配置读取、快照返回和 ACK 后进程校验应能在没有新 Player 帧时完成。普通文件和进程探测保留后台执行，内外两层等待都从 Editor 更新恢复。域卸载时撤销未完成的等待，避免在旧域继续提交。配置仍按最新请求及保存版本发布。
- 沿用 Manager 的操作 ID、原期限、连接代次、会话、请求和 ACK 身份检查。旧连接迟到的工作不得提交，不重放命令，不抢焦点，不改 runInBackground 或 Server 期限。
- 记录握手关键阶段、操作和连接身份、耗时。主线程记录游戏帧和焦点，区分后台读取完成与 Editor 恢复。不记录凭据、nonce 或通信正文。使用已有生命周期日志和错误出口。
- 主窗口和高级设置在没有完成端口探测或探测失败时表示状态未确认，不能把默认 false 当作未监听。展示层只读已有状态。

## 验证场景

前台与后台进入 PlayMode 后应能走完配置读取、快照、ACK 和 Ready。旧连接断开、原期限耗尽或域重载时不得用迟到结果恢复准入。检查无探测、已监听和未监听三种展示。
