# 可选适配器

继承[仓库规则](../../AGENTS.md)。按 [upilot-plugin-development](../../.agents/skills/upilot-plugin-development/SKILL.md) 选择本次任务的契约与验证入口。

SDK 依赖留在各自程序集，核实 defineConstraints 和 versionDefines。区分缺包、禁用、不可调用和忙碌。Flow 接入同时查 Flow 开发契约并使用原回调授权。
