# Unity 生产代码

继承[仓库规则](../AGENTS.md)。按 [upilot-development](../.agents/skills/upilot-development/SKILL.md) 选择本次任务的契约与验证入口。

Unity API 和对象访问在主线程。核对最近 asmdef 或 asmref、版本条件和可选依赖，生产代码不得依赖测试包。新增可导入文件保留唯一 .meta 身份。异步改动先查主线程流程，C# 和程序集变更按根规则登记并验证编译。
