# Core 与 Bridge

继承[仓库规则](../../AGENTS.md)。按 [upilot-runtime-development](../../.agents/skills/upilot-runtime-development/SKILL.md) 选择本次任务的契约与验证入口。

服务命令经 Manager，业务和窗口读取已提交快照。Bridge 核对会话和代次。跨端变更同时查 Server 契约。设置按用户、工程或本机绑定归属保存，重绘不触发提交或探测。
