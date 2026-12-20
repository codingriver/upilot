# AssetProbe

继承[仓库规则](../../AGENTS.md)。按 [upilot-plugin-development](../../.agents/skills/upilot-plugin-development/SKILL.md) 选择本次任务的契约与验证入口。

区分只读审计、写入预览和原计划的一次提交。按 GUID 与 localFileId 验证稳定对象及非目标字段，禁止按名称回退。首错停止后续业务，保留正常核验和自有清理，禁止自动重试、补偿或回滚。
