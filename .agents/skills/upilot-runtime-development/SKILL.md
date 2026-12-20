---
name: upilot-runtime-development
description: 维护 UPilot 仓库内的 Unity 服务生命周期、Bridge、编译与 WriteBatch、首次配置、Python 运行环境、维护重启和 UPM 更新。项目安装操作使用 upilot-setup。
---

# UPilot 运行环境与服务开发

按[根开发约束](../../../AGENTS.md)核对变更依据。先定位事实生产者、提交者和观察者，沿原请求 ID 与期限追踪。Python 实现同时读取 [Server 开发](../upilot-server-development/SKILL.md)。

| 改动 | 读取 |
|---|---|
| FSM、准入和状态显示 | [生命周期](references/lifecycle.md)、[命令和副作用](references/service-operations.md) |
| Hello、会话、Ready、Reload | [握手](references/bridge-bootstrap.md)、[Editor 更新](references/editor-update.md) |
| 写入、模式、编译证据 | [编译与写批](references/compile-writebatch.md) |
| 队列、维护、重启 | [维护](references/service-maintenance.md)、[进程身份](references/platform-process.md) |
| 设置向导、跨项目偏好 | [首次配置](references/setup.md)、[用户设置](references/user-settings.md) |
| 解释器安装或修复 | [环境](references/python-environment.md)、[进程身份](references/platform-process.md) |
| 协调升级和跨域交接 | [包更新](references/package-update.md) |
| 模块能力、工具清单 | [能力视图](references/module-capabilities.md) |

按[验收映射](../upilot-acceptance/SKILL.md)选择直接回归。保持观察路径只读。
