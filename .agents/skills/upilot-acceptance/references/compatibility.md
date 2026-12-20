# 按能力记录覆盖

每个结果附实际 OS/架构、Unity 修订、锁定包版本、宏、管线和测试目标。分开记录 Windows、Intel Mac、Apple Silicon、Built-in、URP 和缺包组合。按[兼容规则](../../upilot-development/references/unity-compatibility.md)区分静态 API 对照、编译、原生测试和真实业务。

macOS 独立 .NET 宿主只验证链接的生产逻辑。Python 依赖矩阵、模拟 Bridge、Gatekeeper、匿名冷安装、真实 Editor 启动和停止各有独立证据。不得因一个环境缺少 SDK 而自动改项目或替换验证对象。
