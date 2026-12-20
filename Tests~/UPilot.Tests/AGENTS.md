# 共享测试包

继承[仓库规则](../../AGENTS.md)。按 [upilot-acceptance](../../.agents/skills/upilot-acceptance/SKILL.md) 选择本次任务的契约与验证入口。

两套验收工程共用此包。测试、Flow 来源、Step 和夹具在此维护，不复制至项目 Assets。预期失败核对完整错误集合。只清理自有资源，保留原用户偏好和未保存现场。

改动 Flow 来源、步骤组或目录结构时，按[共享来源与 Runner 验收](../../.agents/skills/upilot-acceptance/references/flow-acceptance.md)检查整份清单、受影响的测试项和引用。移动文件时保留对应的 Unity `.meta` 身份。
