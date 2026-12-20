# UPilot 开发契约索引

从受影响的行为选择入口。跨端同时查生产者和消费端。下列路径均从仓库根解析，验收选择见[测试映射](../../upilot-acceptance/references/validation-map.md)。

| 行为 | 内部契约与源码入口 | 对外用法 |
|---|---|---|
| 生命周期、Bridge、编译、配置、维护、升级 | [运行环境开发](../../upilot-runtime-development/SKILL.md)，Editor/Core、Lifecycle、PythonEnvironment | [安装](../../../../skills/upilot-setup/SKILL.md)、[编译](../../../../skills/upilot-mcp/references/editor-operations.md) |
| MCP、代理、Task、权限、队列 | [Server 开发](../../upilot-server-development/SKILL.md)，upilotserver~/src/upilot_mcp | [工具路由](../../../../skills/upilot-mcp/references/tool-routing.md) |
| Flow、Step、输入、Runner | [Flow 开发](../../upilot-flow-development/SKILL.md)，Editor/Flow、Core/RuntimeUi* | [Flow 使用](../../../../skills/upilot-flow/SKILL.md) |
| 资源审计、编辑、执行 | [审计](../../upilot-plugin-development/references/assetprobe.md)、[提交](../../upilot-plugin-development/references/assetprobe-editing.md)，Editor/AssetProbe | [工作台](../../../../skills/upilot-assetprobe/SKILL.md) |
| Hook、UI 属性追踪 | [追踪](../../upilot-plugin-development/references/tracer.md)，Editor/Optional/MonoHook.Tracing | [追踪器](../../../../skills/upilot-tracer/SKILL.md) |
| 内存、布局、渲染、单帧与窗口插件 | [插件开发](../../upilot-plugin-development/SKILL.md)，Editor/Optional 与各独立业务程序集 | [诊断](../../../../skills/upilot-diagnostics/SKILL.md)、[布局](../../../../skills/upilot-mcp/references/ugui-layout.md) |
| 反射、Eval、Emit、QuickDebug | [执行工具](../../upilot-server-development/references/source-development.md#执行工具契约)，Editor/Execution/Core 与 QuickDebug | [执行指南](../../../../skills/upilot-mcp/references/execution-tools.md) |
| 日志、截图、报告、留存 | [日志](logging.md)、[存储](storage-and-evidence.md)，Editor/Outputs、FastCapture、Core | [证据](../../../../skills/upilot-diagnostics/references/evidence-retention.md) |
| 原生测试、构建及业务验收 | [仓库验收](../../upilot-acceptance/SKILL.md)，Tests~/UPilot.Tests | [测试和构建](../../../../skills/upilot-mcp/references/native-tests-builds.md) |
| Agent、Skill、质量和发布 | [模板](template-maintenance.md)、[CI](ci-evidence.md)、[发布](release-workflow.md)，skills 与 .github/workflows | [项目集成](../../../../skills/upilot-setup/references/installation.md) |

跨模块通用契约见[开发入口](../SKILL.md)。历史证据不能补全未定义行为。
