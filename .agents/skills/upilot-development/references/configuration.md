# 配置归属

| 位置 | 写入边界 |
|---|---|
| 工程 .upilot/config.json | 工程端点、写入授权、项目输出与运行偏好。配置损坏沿用严格失败。 |
| 用户 ~/.upilot/settings.json | 共享配置、登记、Token、自动化授权和默认 Python。按[用户设置](../../upilot-runtime-development/references/user-settings.md)区分运行默认与严格保存。 |
| EditorPrefs | 按既有项目键保存本机解释器绑定、完成标记、历史和工作台偏好。 |
| SessionState | Editor 进程内跨域标记。启动期 Unity 设置统一经 [CheckAndApplyStartupConfiguration 约定](../../../../AGENTS.md#testing-and-validation)。 |

核对首次安装、已有配置、字段无效和重新聚焦。区分显式保存、启动配置、配置热刷新及运行时只读观察。客户端注册见[设置](../../upilot-runtime-development/references/setup.md)。
