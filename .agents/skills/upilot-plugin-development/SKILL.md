---
name: upilot-plugin-development
description: 在 UPilot 源码仓库开发 Editor 插件、AssetProbe、MonoHook Tracer、Memory Explorer、UGUI Layout、渲染诊断和 Frame Debugger，处理可选程序集及 Flow 接入。
---

# UPilot 插件开发

先核对[根开发规则](../../../AGENTS.md)和[插件架构](references/plugin-architecture.md)。改任务入口时检查[准入](references/plugin-admission.md)和[多入口调用](references/plugin-mcp-flow.md)。

| 模块 | 开发资料 |
|---|---|
| 资源工作台 | [扫描和身份](references/assetprobe.md)、[预览提交](references/assetprobe-editing.md)、[适配器](references/assetprobe-adapters.md) |
| 调用追踪 | [物理 Hook](references/tracer.md)、[UI 追踪](references/tracer-ui.md) |
| 内存和布局 | [内存租约](references/memory-explorer.md)、[布局编辑](references/ugui-layout.md) |
| 渲染、暂停截图、运行时写入 | [渲染事实](references/rendering.md)、[单帧和截图](references/frame-debugger.md) |
| 其他扩展与依赖 | [窗口扩展](references/editor-extensions.md)、[第三方来源](references/third-party.md) |

按[仓库验收](../upilot-acceptance/SKILL.md)选择启用、禁用和缺依赖场景。
