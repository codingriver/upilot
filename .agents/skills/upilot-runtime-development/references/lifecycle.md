# 生命周期与准入

[根状态约束](../../../../AGENTS.md#global-lifecycle-state-authority)定义唯一写入者。先列出受影响命令入口、状态写点、提交前后快照和订阅者。Unity 从 [Lifecycle/Core](../../../../Editor/Lifecycle/Core) 的状态文件追至 UPilotMcpServerManager.Fsm 与 Lifecycle，Python 从 [controller.py](../../../../upilotserver~/src/upilot_mcp/connection/controller.py) 追到 server.py。新全局区分要覆盖转换、持久化、恢复与测试。业务进度不参与服务准入。

用假单调时钟覆盖终态后迟到回执、超时、重复请求、订阅者抛错和无订阅者。比较连接断开、域卸载和真实重启前后的服务 lifetime、原业务资格及新准入。只读 Health、状态页刷新和端口观测不得推动转换。
