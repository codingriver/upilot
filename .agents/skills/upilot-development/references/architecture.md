# 代码入口和依赖

第三方客户端经 Streamable HTTP 到 Python MCP，内部 WS 连接 Unity Bridge。按[跨端路径](cross-endpoint-protocol.md)定位命令。Editor/Core 负责编排，Lifecycle/Core、Execution/Core、Flow 的纯程序集及 Outputs 按 asmdef 保持依赖方向。检查最近的 asmref 后再判断真实程序集，例如 QuickDebug 和 TestSupport。

[可选插件](../../upilot-plugin-development/references/plugin-architecture.md)通过适配器接入。生产包不引用 Tests~/UPilot.Tests。Samples~ 的公开使用示例与内部专用夹具分开。变更边界时查 asmdef 引用、defineConstraints、versionDefines 和实际解析包，确认禁用配置下基础调用仍可编译。
