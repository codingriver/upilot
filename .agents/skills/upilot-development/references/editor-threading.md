# Editor 调度

从实际入口跟踪启动线程、每个 await 后的继续执行、完成信号和清理。Unity API 和对象快照在主线程，普通 IO 与进程探测在后台。旧域结束撤销回调资格，返回主线程后重验代次、授权和期限。

区分[Editor 更新](../../upilot-runtime-development/references/editor-update.md)和[Player 帧采样](../../upilot-flow-development/references/runtime-ui.md)。挂起 Player 时检验握手和截图恢复，真实手势只能按 Player 帧推进。测试与等待细节遵守[异步规则](async-testing.md)。
