---
name: upilot-acceptance
description: 为 UPilot 自身变更选择定向编译、EditMode、PlayMode、Flow、pytest 或平台验收，核对源码、工程、原运行身份、清理与证据。
---

# UPilot 仓库验收

按[仓库授权范围](../../../AGENTS.md#testing-and-validation)选最窄的直接回归。先读[项目选择](references/project-identity.md)与[验证映射](references/validation-map.md)，再按任务读取下列资料。

- Unity 变更使用[编译核对](references/unity-compile.md)、[原生测试](references/native-tests.md)和[正式验收流程](references/acceptance.md)。异步路径先读[主线程规则](../upilot-development/references/async-testing.md)。
- 改动 Flow 文件、步骤组、目录、Runner 发现与缓存，或执行真实业务场景时，使用[Flow 验收](references/flow-acceptance.md)。新增测试读[隔离与清理](references/fixture-isolation.md)。
- 对版本和平台结论检查[兼容矩阵](references/compatibility.md)。脚本选择见[冒烟和 CI](references/smoke-and-ci.md)。
- 现场失联读[恢复](references/recovery.md)。交付查[证据](references/evidence.md)。
- 仅修改规则和技能遵循[源检查及安装验证](../upilot-development/references/template-maintenance.md)。
