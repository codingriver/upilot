# Python MCP Server

继承[仓库规则](../AGENTS.md)。按 [upilot-server-development](../.agents/skills/upilot-server-development/SKILL.md) 选择本次任务的契约与验证入口。

变更公开工具同步核对直调与代理、Schema、描述、权限、错误及 Unity 读写双方。避免在事件循环运行阻塞 IO。只让 Controller 提交连接状态，普通队列只存内存，按归属保留证据。定向运行 tests 下相关 pytest。
