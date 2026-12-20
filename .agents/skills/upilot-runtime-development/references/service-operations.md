# 服务命令与已派发动作

沿 UPilotBootstrap、菜单、面板、维护及更新入口追到 Manager 命令，再检查 Operation、Preparation、ProcessEffects、Recovery、TransportRetry。执行层只返回与本次进程和请求绑定的事实。按[操作约定](../../../../AGENTS.md#service-operation-implementation)区分可被取代的纯 Attach/Reconnect 和含进程副作用的事务。

模拟编译打断、连续重载、准备完成迟到、Stop 清除待接意图。验证只生成一个关联后继且首次立即尝试，原操作终态和期限可追溯。对已派发或未知的启动、停止、重置，检查跨度内派发次数、旧进程退出、端口释放以及新会话 bootstrap。
