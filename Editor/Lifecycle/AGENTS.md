# 生命周期核心

继承[仓库规则](../../AGENTS.md)。按 [upilot-runtime-development](../../.agents/skills/upilot-runtime-development/SKILL.md) 选择本次任务的契约与验证入口。

保持纯程序集与单一状态写入者。每个状态独立文件，使用原单调期限和派发回执。先检查全部命令入口和恢复逻辑，再以假时钟覆盖迟到、取消、超时和重复事件。
