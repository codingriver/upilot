# Python Server 源码运行与联调

UPilot MCP Server 向 AI 客户端提供 Streamable HTTP 工具，通过内部 WebSocket 把需要 Editor 执行的命令交给 Unity Bridge。基础 Flow 随 Core 提供，涉及可选 UI Provider 的计划按目标 Editor 实际提供的能力准入。[项目 README](../../../../README.md) · [Flow 技能](../../../../skills/upilot-flow/SKILL.md)

## Python 环境与启动

以下命令在仓库的 `upilotserver~/` 目录执行。使用 Python 3.11 或更高版本，优先复用该目录已有的开发环境。准备新的虚拟环境时，`python -m pip install -e ".[dev]"` 安装源码包和 pytest。仅从源码运行时可用 `python -m pip install -r requirements.txt` 安装运行依赖。

源码包在 `src/upilot_mcp/`，Python 导入名是 `upilot_mcp`，分发名是 `upilot-mcp`。源码入口是 `run_upilot_mcp.py`。安装包同时提供 `upilot` 和 `upilot-mcp` 两个命令。[包元数据和命令入口](../../../../upilotserver~/pyproject.toml)

```text
python run_upilot_mcp.py --version
python run_upilot_mcp.py --transport http --project-path "<Unity 工程绝对路径>"
```

第一条打印版本后退出。第二条用于单独启动源码 Server，需把占位符换成目标工程的绝对路径。它读取该工程的 `.upilot/config.json`。在仓库根执行时，将脚本路径写为 `upilotserver~/run_upilot_mcp.py`。对 Unity 管理的服务，从 Manager 发起启动和重启，其启动参数还包含 Editor PID 和工程日志路径。[Unity 启动参数](../../../../Editor/Core/ServerLaunchSpec.cs)

| 选项 | 环境变量 | 取值与用途 |
| --- | --- | --- |
| `--project-path` | `UPILOT_CONFIG` 可指定配置文件 | 显式工程路径优先。两者均省略时，从当前工作目录读取 `.upilot/config.json`。 |
| `--transport` | `UPILOT_TRANSPORT` | 默认 `http`。第三方 MCP 客户端使用 Streamable HTTP，`stdio` 仅供内部兼容测试。 |
| `--http-host`、`--http-port` | `UPILOT_HTTP_HOST`、`UPILOT_HTTP_PORT` | 客户端使用的 HTTP 监听地址，默认 `127.0.0.1:8011`。 |
| `--host`、`--port` | `UPILOT_HOST`、`UPILOT_PORT` | Unity Bridge 使用的 WebSocket 监听地址，默认 `127.0.0.1:8765`。 |
| `--label` | — | 诊断显示名，默认取当前工作目录名。 |
| `--log-file` | `UPILOT_LOG_FILE` | 源码启动脚本把文件路径补入尚未设置的环境变量。已安装的命令也可用此变量指定路径。Server 从项目配置 `outputs.logLevel` 读取启动级别，默认 Info；常规日志写到 stderr 及已配置的日志文件，真实错误和异常始终可见于 stderr。旧 `--log-level` 参数仍可随启动命令传入。 |

## 连接与排障

- **客户端能访问 HTTP 但调不到工具。** 检查注册 URL 是否包含 `/mcp`，默认是 `http://127.0.0.1:8011/mcp`。浏览器打开根页面只验证 HTTP 可达。客户端注册使用 URL，服务由 Unity 或独立的 Server 进程启动。[客户端配置示例](../../../../upilotserver~/mcp.example.json)
- **MCP 有响应但 Unity 未就绪。** 确认目标工程以普通 Editor 模式打开，已加载 `io.github.codingriver.upilot`，Bridge 连接的地址与 Server 的 WebSocket 监听地址一致。在 `unity_mcp_status` 核对 `paths.unityProjectAbsolute`、`connected` 和 `serverReady`。在已安装源码包的环境可用 `python -m upilot_mcp.client_probe --url http://127.0.0.1:8011/mcp --project "<Unity 工程绝对路径>"` 对已有端点作只读握手，URL 取目标工程的实际值。[客户端探测流程](../../../../skills/upilot-setup/references/client-configs.md#restricted-client-handshake)
- **端口冲突或连错工程。** 给同时运行的工程分配各自的 HTTP 和 WebSocket 端口对及 MCP 注册名。更改 HTTP 端口时同步客户端 URL，更改 WebSocket 端口时同步 Unity Bridge 配置。
- **非 ASCII 路径或日志乱码。** 在启动 Python Server 的进程环境中设置 `PYTHONUTF8=1`。

## 执行工具契约

- `unity_reflection_call` 在派发前校验两种互斥请求形态。类型和方法名走 `reflection.call`，单个表达式走 `csharp.eval` 的 `reflection-expression` 配置。保持单一公开反射入口及现有解释器，避免重新接入已退役的 Roslyn 路由。[反射派发实现](../../../../upilotserver~/src/upilot_mcp/domain/reflection_service.py)
- 修改 `csharp_eval`、`reflection_emit_type`、`execution_session` 等执行工具时，同时核对 FastMCP 声明和 Registry 注册。工具描述应说明参数形态、session 所有权、副作用和重试边界，复杂参数在 schema 中描述。注册版本和已注册工具清单取自当前实现。[工具声明](../../../../upilotserver~/src/upilot_mcp/mcp_tools/execution_tools.py) · [Registry](../../../../upilotserver~/src/upilot_mcp/tool_registry.py)
- 修改 C# 子集时，对齐 Unity Bridge 能力、`unity_capabilities_get` 的 `execution` 字段和公开 schema。跨调用保留的闭包或异步委托需要 session，异步委托只接受返回 `Task` 或 `Task<T>` 的签名。参数描述或新增能力字段沿用当前 Registry 版本，工具集合或 Registry 语义变动时再评估版本。公开用法变化按仓库流程更新 Agent/Skill，并按已选 Unity 版本定向验收。[执行工具用法](../../../../skills/upilot-mcp/references/execution-tools.md) · [仓库验收流程](../../upilot-acceptance/references/acceptance.md)

## 测试与构建入口

`tests/` 存放 pytest，`scripts/` 存放验收客户端和辅助脚本。按变更选具体用例，例如执行工具派发可运行 `python -m pytest -q tests/test_execution_tools.py`。需要固定的 Python 冒烟集合时运行 `python scripts/run_smoke_tests.py --layer python`，选择器由[冒烟清单](../../../../Tests~/SmokeTests.json)定义。

UPM 内 Python 源码服务的发布资产与验证见 [deploy/README.md](../../../../upilotserver~/deploy/README.md)。
