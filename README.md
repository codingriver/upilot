# UPilot

让 Codex、Claude Code、Cursor、OpenCode 等 AI Agent 直接操作 Unity Editor。

UPilot 会在 Unity 中启动本地 MCP 服务，并为常见 Agent 自动写入项目级连接配置。配置完成后，你可以直接让 Agent 查看场景、检查编译错误、读取 Console、修改 GameObject、管理资源、运行测试或构建任务。

> Unity：`2022.3` 或更高
>
> Windows 和 macOS 均使用随 Unity 包交付的 Python 服务，缺少解释器时由一键配置自动准备。
>
> 默认 MCP 地址：`http://127.0.0.1:8011/mcp`

> 教程截图来自 Windows 上的 Unity 2022.3。不同 Unity 版本或编辑器主题下，界面外观可能略有差异，请以实际界面提示为准。

> Agent 操作指南见 [分发 Skill](skills/upilot-mcp/SKILL.md)，仓库维护见 [开发契约索引](.agents/skills/upilot-development/references/contract-index.md)。

## 2 分钟上手

安装 Unity 包 → 自动配置并启动 → 验证连接，即可开始使用。首次下载和 Unity 编译的耗时取决于网络与项目规模。

### 1. 安装 Unity 包

在 Unity 中打开：

```text
Window > Package Manager
```

点击左上角 `+`，选择 **Add package from git URL...**，输入：

```text
https://github.com/codingriver/upilot.git#v0.3.80
```

点击 **Add**，等待 Unity 完成包导入和脚本编译。以上链接固定安装 `v0.3.80`。安装其他正式版本时，把标签替换为对应的 `vMAJOR.MINOR.PATCH`。

*输入 UPilot Git URL 后点击右侧 Add。*

### 2. 在 Unity 中安装服务并配置 Agent

包导入完成后，Unity 会自动打开 UPilot 设置界面。如果没有自动打开，请选择：

```text
UPilot > 打开 UPilot
```

首次打开时检查「允许 Agent 通过 MCP 修改当前 Unity 项目」，需要只读时取消勾选。点击 **自动配置并启动**，等待主面板显示 **已就绪**。UPilot 自动分配端口、按需准备运行环境，并为新项目配置 Codex、Claude Code、Cursor 和 OpenCode。

### 3. 重启 Agent 并验证

首次写入配置后，请重新启动 Agent 客户端，或重新加载当前项目窗口，使 MCP 工具列表刷新。

然后对 Agent 说：

```text
请调用 unity_mcp_status，确认 UPilot 已连接，并检查当前 Unity 工程路径。
```

成功时应满足：

- `connected: true`
- `serverReady: true`
- 返回的 Unity 工程路径与当前项目一致

现在可以开始使用 UPilot。

在 **高级设置 → 常规 → 周期与超时** 中，可配置心跳、Health、Domain Reload 复核、窗口观察、包更新恢复、重连和界面刷新。Bridge 心跳默认 3 秒，HTTP Health 默认 10 秒；服务验证就绪后，Health 由服务统一持有，所有窗口关闭后仍运行，多开窗口不增加检查器。周期设置调整后续调度，有限观察保留开始时固定的期限；长心跳间隔不会放宽 Editor 主线程新鲜度要求。

## UPilot 能做什么

UPilot 是 AI Agent 与 Unity Editor 之间的桥梁：Agent 通过 MCP 工具读取真实的 Unity 状态，并在授权后执行修改，而不只是生成一段代码供你手动粘贴。

| 功能 | 可以让 Agent 做什么 |
|---|---|
| 项目与场景检查 | 读取工程路径、Editor 状态、已打开场景、对象层级和组件信息 |
| 场景与对象编辑 | 创建或修改 GameObject、Transform、Component，管理场景与 Prefab |
| 资源与项目设置 | 查找、导入和管理资源，处理材质、贴图及项目设置 |
| 编译与 Console 诊断 | 查看 Unity 编译结果、定位 Error/Warning，修改脚本后同步并等待编译验证 |
| 测试与构建 | 运行 Unity 测试或构建任务，查询进度并获取最终结果和产物 |
| 截图与日志取证 | 获取编辑器画面、采集 Console 日志，为问题定位和测试保留证据 |
| 自动化步骤（UPilot Step） | 将业务测试组织为完整步骤计划，由执行器统一处理超时、取消、清理和报告 |
| 受控 C# 执行 | 调用已加载方法、验证并执行受限 C# 语句，用会话管理跨调用状态 |
| Agent 自动配置 | 为 Codex、Claude Code、Cursor、OpenCode 配置 MCP 连接，并同步规则和 Skill |
| 多项目连接 | 为不同 Unity 项目分配独立端口，通过返回的工程路径确认操作目标 |
| 测试与诊断 | UPilot Flow 统一业务测试编排；可选 UI Provider 提供版本相关能力；UPilot 追踪器观察对象事件 |

具体工具是否可调用取决于当前 Unity 连接、可选 Provider 与项目授权。基础 Flow、普通 UITK 和 IMGUI 内置提供；官方 UITK 测试扩展、InputSystem Provider 和追踪点位按需启用。修改脚本、资源或项目设置前，请确认目标并按界面提示授权。

在 **高级设置 → Flow → 用例内容准备时机** 中，可以分别设置 JSON/YAML 和 C# 在运行前统一准备，或在对应的用例开始前准备。延迟模式先固定主文件、列表和顺序，再按需加载依赖、捕获配置并编译；共享夹具和旧式 C# 整份计划入口按组准备。

在 **高级设置 → 插件** 中，可管理 Console 日志复制、Hierarchy 工具和 Renderer 排序编辑。开关保存在用户设置中，点击“保存设置”后生效；默认仅开启 Hierarchy 工具。

**AssetProbe / 资源分析、编辑与执行工作台** 作为包内独立 Editor 模块提供，默认关闭；在 **高级设置 → 插件** 中手动启用。一个插件开关涵盖 21 种只读审计、Sprite 批量引用替换、Prefab/组件/Importer 编辑，以及创建、复制、移动、删除和注册资源动作。本地界面不要求 MCP Server 运行。审计保留 `unity_assetprobe_scan/status/results/cancel`；编辑通过类型化预览、一次性计划执行、状态和分页结果接口进入同一占用管理。首个失败停止后续操作并打印红色错误、记录日志；不自动重试、回滚或保存恢复状态。见 [审计指南](skills/upilot-assetprobe/references/asset-audits.md)与[资源操作指南](skills/upilot-assetprobe/references/asset-operations.md)。

AssetProbe 内的 **资源工作台** 支持资源/目录收藏、分组筛选、最近访问和 GUID/路径定位。启用插件后，在 Project 中右键选择 **AssetProbe** 可复制路径或 GUID、加入收藏、打开工作台；审计结果也可加入收藏或继续导航到适用的依赖、Prefab 审计。导航只填充目标，点击“开始检查”后才执行扫描。收藏按当前项目和本机用户保存，以 GUID + localFileId 定位，资源移动后仍可解析，失效收藏保留以便手动移除。最近访问仅在工作台页面已创建、窗口仍打开且插件启用时记录；关闭窗口或停用插件后不再记录。收藏和定位不需要启动 MCP Server。

编辑页提供 Sprite 精确选择、多映射引用、指定动画曲线/Selectable 状态和 Tilemap 格子替换；Scene 内存编辑保留 Undo，保存单独执行。删除预览发现已知外部直接引用时阻止执行。项目动作 SDK 只运行明确注册的类型化动作；Sprite 与 Texture 配方复用现有 Flow 验证、执行和报告。UGUILayout 提供导航并参与文档占用检查，UI 属性追踪则归现有 Tracer。

已有独立 `io.github.codingriver.assetprobe` 的项目需先核对并备份定制，接入内置版时移除旧包依赖，避免重复程序集和资源 GUID；保留原源码、配置与用户偏好。不要同时安装两份 AssetProbe。具体步骤见 [AssetProbe 迁移说明](skills/upilot-assetprobe/references/migration.md)。

## 环境要求

| 项目 | 要求 |
|---|---|
| Unity | 2022.3 或更高版本 |
| 系统 | Windows x64、macOS Intel 和 Apple Silicon 支持自动准备 Python 服务环境 |
| Agent | Codex、Claude Code、Cursor、OpenCode，或支持 Streamable HTTP MCP 的客户端 |
| Git | Unity 通过 Git URL 安装包时需能调用 Git |
| 网络 | Git 包和服务下载使用 GitHub；准备 Python 运行时及安装依赖时还会连接 Astral 的 Python 分发 CDN 和 PyPI |

UPilot 默认只监听本机地址 `127.0.0.1`。Unity Editor 必须保持打开，Agent 才能操作当前项目。

## 完整安装教程

### 方式一：通过 Unity Package Manager 安装（推荐）

1. 打开 Unity 项目。
2. 选择 `Window > Package Manager`。
3. 点击左上角 `+`。
4. 选择 **Add package from git URL...**。
5. 输入以下地址并点击 **Add**：

*点击左上角加号，然后选择“Add package from git URL...”。*

```text
https://github.com/codingriver/upilot.git#v0.3.80
```

安装完成后，Package Manager 中应显示包名 **UPilot**，包标识为：

```text
io.github.codingriver.upilot
```

### 方式二：手动修改 manifest.json

如果 Package Manager 无法添加 Git URL，可以打开 Unity 项目的 `Packages/manifest.json`，在 `dependencies` 中加入：

```json
{
  "dependencies": {
    "io.github.codingriver.upilot": "https://github.com/codingriver/upilot.git#v0.3.80"
  }
}
```

如果文件中已有其他依赖，请只增加这一项，并注意上一项末尾的逗号。保存后返回 Unity，等待包解析和脚本编译完成。

## 首次配置教程

### 一键配置与高级选项

默认直接点击 **自动配置并启动**。首次准备运行环境可能需要联网，已验证的环境可以离线复用。按钮下方的 **高级选项** 可以独立调整两项设置。

- **网络端口** 默认自动分配，也可以手动指定 Host、Bridge WS 和 MCP HTTP。手动端口冲突时保留输入。
- **Server 运行环境** 默认自动配置，选择 **已有环境** 可从 PATH 列表选择或浏览本机 Python 解释器。

手动指定端口或 Python 后，点击 **配置并启动**。配置失败后可点击 **重新配置并启动**。服务已就绪时，按钮显示 **保存配置**，不会重复启动。

普通启动保留项目地址。已有项目端口冲突时，在设置页点击 **自动修复并启动**，或在主面板点击 **一键修复**。UPilot 只更换冲突的端口并同步四种 Agent 的项目配置。若 HTTP 端口改变，请更新外部手填的 MCP 地址。权限修改保存后在 Unity Console 输出 Warning，无需再次确认。

### 配置过程中会发生什么

UPilot 会自动处理以下内容：

- 为当前 Unity 项目选择可用的本地端口。
- 检查并准备 Python 环境。
- 为 Codex、Claude Code、Cursor 和 OpenCode 写入项目级 MCP 连接，无需提前安装客户端。
- 写入或更新 UPilot 管理的 Agent 规则。
- 同步 UPilot Skill：Codex、Cursor 与 OpenCode 使用共享的 `.agents/skills` 安装，Claude Code 使用 `.claude/skills` 安装。
- 验证配置，启动服务并确认 Unity 连接。

已有配置文件中的其他 MCP 服务和用户内容会尽量保留。UPilot 管理的内容使用独立标记或独立配置项进行更新。

### MCP 地址

默认地址是：

```text
http://127.0.0.1:8011/mcp
```

实际地址会显示在 UPilot 主界面的 **MCP 地址** 区域，点击 **复制** 即可复制。

> 请始终使用界面显示的实际地址。多项目或端口冲突时，UPilot 可能会选择其他 HTTP 端口。

不要把 Unity Bridge 的 WebSocket 地址配置给 Agent。WebSocket 仅供 UPilot 内部连接使用。

## Codex、Claude Code、Cursor 与 OpenCode

推荐通过 Unity 的 UPilot 界面自动配置。以下内容仅用于检查配置或自动配置不可用时手动处理。

### Codex

项目配置文件：

```text
.codex/config.toml
```

配置内容：

```toml
[mcp_servers.upilot]
url = "http://127.0.0.1:8011/mcp"
startup_timeout_sec = 10
tool_timeout_sec = 300
```

Codex 还会使用项目中的 `AGENTS.md` 和 `.agents/skills/upilot-mcp`。因此，除了 MCP 配置外，建议同时在 UPilot 界面更新 **Skill**。

### Claude Code

项目配置文件：

```text
.mcp.json
```

配置内容：

```json
{
  "mcpServers": {
    "upilot": {
      "type": "http",
      "url": "http://127.0.0.1:8011/mcp"
    }
  }
}
```

Claude Code 的 UPilot 使用规则会同步到项目规则文件中，按需工作流安装在：

```text
.claude/skills/upilot-mcp
```

### Cursor

项目配置文件：

```text
.cursor/mcp.json
```

配置内容：

```json
{
  "mcpServers": {
    "upilot": {
      "url": "http://127.0.0.1:8011/mcp"
    }
  }
}
```

Cursor 的 UPilot 规则位于：

```text
.cursor/rules/upilot-unity-mcp.mdc
```

Cursor 官方支持项目级 `.agents/skills`，因此与 Codex 共享：

```text
.agents/skills/upilot-mcp
```

### OpenCode

项目配置文件优先使用：

```text
opencode.json
```

如果项目已经使用 `opencode.jsonc`，UPilot 会保留该文件并只更新其中的 `mcp.upilot`：

```json
{
  "$schema": "https://opencode.ai/config.json",
  "mcp": {
    "upilot": {
      "type": "remote",
      "url": "http://127.0.0.1:8011/mcp",
      "enabled": true,
      "timeout": 30000
    }
  }
}
```

OpenCode 原生读取项目根目录 `AGENTS.md`，并与 Codex、Cursor 共享：

```text
.agents/skills/upilot-mcp
```

OpenCode 还会发现 `.claude/skills` 和 `.opencode/skills`。如果多个目录存在同名 UPilot Skill，UPilot 会比较内容哈希；内容不同会显示为 Skill 冲突，不能标记为已就绪。

手动修改配置后，请重启或刷新 Agent 客户端。

## 如何确认安装成功

### 在 Unity 中确认

打开 `UPilot > 打开 UPilot`，检查：

- 顶部状态为 **已就绪**。
- 主界面显示 MCP 地址。
- 常用 Agent 显示 **MCP 已配置**。
- Codex、Claude Code、Cursor 和 OpenCode 都显示独立的规则、MCP 配置与 Skill 状态。

### 在浏览器中检查服务

打开：

```text
http://127.0.0.1:8011/health
```

如果 UPilot 使用了其他端口，请把 `8011` 替换成主界面显示的端口。

直接用浏览器打开 `/mcp` 可能返回 `406 Not Acceptable`，这是正常现象，因为 `/mcp` 是 MCP 通信端点，不是普通网页。健康检查应使用 `/health`。

### 在 Agent 中确认

发送：

```text
请调用 unity_mcp_status，并告诉我：
1. connected 和 serverReady 是否为 true；
2. 当前连接的 Unity 工程路径；
3. Unity 是否正在编译或进入 Play Mode。
```

如果返回的工程路径不是你正在处理的项目，请先停止操作，切换到正确的 MCP 地址后再继续。

## 第一次使用 UPilot

建议先从只读任务开始，确认连接和项目识别都正确。

### 查看项目与场景

```text
请使用 UPilot 检查当前 Unity 项目、已打开场景和场景层级，只做分析，不修改任何内容。
```

### 检查编译错误

```text
请使用 UPilot 检查当前 Unity 编译状态和编译错误，说明错误原因，暂时不要修改代码。
```

### 检查 Console

```text
请使用 UPilot 读取最近的 Unity Console Error 和 Warning，并按优先级汇总。
```

### 修改场景对象

```text
请使用 UPilot 在当前场景创建一个名为 TestRoot 的空 GameObject，创建前先确认当前场景，完成后再次读取对象验证结果。
```

### 修复代码并编译

```text
请分析当前编译错误，修复相关 C# 代码，然后让 Unity 同步并编译，最后确认没有新的编译错误。
```

### 运行测试或长任务

```text
请使用 UPilot 运行项目的 EditMode 测试，持续查询任务状态，直到成功、失败或取消，并汇总最终结果。
```

对于测试、构建和其他异步任务，仅“开始执行”不代表完成。应要求 Agent 持续查询，直到得到最终结果。

## 主界面说明

通过 `UPilot > 打开 UPilot` 打开主界面。

*主界面优先显示整体状态、Agent 是否可用和 MCP 地址；版本、端口与内部连接信息收纳在“运行详情”中。*

### 服务状态

- **已就绪**：可以直接让 Agent 操作 Unity。
- **正在启动/正在重启**：等待几秒钟，不需要重复点击。
- **需要修复**：点击 **一键修复**，UPilot 会尝试修复服务路径、端口或连接。
- **已停止**：点击 **启动 UPilot**。

### 重启 UPilot

服务已就绪时，点击右上角 **⋮ > 重新启动**。重启会同时重建 MCP 服务和 Unity 连接，常用于：

- Agent 突然无法调用工具。
- Unity 重新加载脚本后连接未恢复。
- 修改端口或服务设置后重新连接。
- MCP 工具调用持续超时。

重启 UPilot 后，如果 Agent 的工具列表仍未刷新，再重启或重新加载 Agent 客户端。

### Agent 配置

主界面会列出 Codex、Claude Code、Cursor 和 OpenCode，显示“检查中”“已配置”“待更新”或“配置失败”。展开任意 Agent 后，都会以相同顺序和相同视觉权重显示三项：**Agent 规则**、**项目 MCP 注册**、**Skill 技能**。

每一项都提供 Tooltip：鼠标悬停时会显示可用的绝对文件/目录路径、当前版本与目标版本、MCP 当前/目标 URL、内容哈希、错误或适用性说明。状态检查与更新入口彼此独立，不再把 Agent 规则和 Skill 合并成一个状态。

**项目 MCP 注册** Tooltip 会区分已注册、当前可用和当前可调用的 MCP 工具数量，并显示工具注册表版本及主要分类。可调用数量会受到 Unity 连接、功能开关和项目写入授权影响。

**Skill 技能** Tooltip 显示该 Agent 项目级 Skill 根目录、已安装 Skill 数量和名称、UPilot Skill 数量、能力覆盖，以及 Skill 文档实际引用的 MCP 工具数量和主要关联工具。Skill 数量与 MCP 工具数量是两个不同维度，不应共用同一个数字。

- **重新配置** 只检查和修复当前 Agent 的项目 MCP 配置。
- **更新规则**：为当前 Agent 更新对应的 UPilot Agent 规则。
- **更新 Skill**：权威同步所有 UPilot Skill 目标；Codex、Cursor 与 OpenCode 共用 `.agents/skills`，Claude 使用独立的 `.claude/skills`。
- **更新全部** 自动补齐四种 Agent 的 MCP 连接，更新过期条目并同步规则和 Skills。正确的连接文件保持原样。
- **检查配置** 位于“更新全部”右侧的下拉菜单中，只刷新状态。

新旧项目均自动配置四种 Agent，旧项目曾单选或全部关闭也会补齐。已配置只表示项目文件通过检查，实际连接请查看客户端连接状态。首次配置后请重新加载客户端。

单个文件损坏或被占用时，其余 Agent 和服务仍可继续配置。例如页面显示“Agent 配置完成 3/4，配置失败：Claude Code”，可展开 Claude Code 查看文件路径，修复后点击 **重新配置**。

Claude Code、Codex、Cursor 和 OpenCode 都支持 UPilot Skill。Claude Code 使用 `.claude/skills`；Codex、Cursor 和 OpenCode 默认共享 `.agents/skills`，避免重复维护。Cursor 与 OpenCode 的 Tooltip 会列出其可发现的项目级 Skill 目录，按 Skill 名称去重统计，并在同名副本内容哈希不一致时显示冲突。

UPilot 按工作内容提供以下 Skill，同一套 MCP 服务即可支持，无需增加服务或连接配置：

| Skill | 用途 |
| --- | --- |
| `upilot-mcp` | 日常 Unity Editor、场景/资源、反射、原生测试与构建 |
| `upilot-flow` | 业务 FlowStep、JSON/YAML/C# 用例、校验、执行与报告 |
| `upilot-diagnostics` | 编译、Console、连接异常、卡死与运行时诊断 |
| `upilot-tracer` | 明确请求的追踪点配置、事件和调用栈分析 |
| `upilot-assetprobe` | 资源审计、Sprite 与类型化批量编辑、资源管理及注册动作；预览、执行和结果验证 |
| `upilot-setup` | 安装、客户端配置、包升级与 Agent/Skill 同步 |

每个 Skill 分别安装到 `.agents/skills/<名称>` 和 `.claude/skills/<名称>`。同步包含三份规则文件以及每个 Skill 的两份安装目录。升级时，旧 `upilot-unity-mcp` 目录会在全部新目标验证成功后完整备份并退役；原 Cursor 规则路径继续保留。

UPilot 的规则 managed block、清单声明的 Skill 与包版本绑定，因此首次安装、重复安装、UPM 升级与自动刷新都会权威同步。检测到本地修改、无元数据或无法验证的旧副本时，会先备份到 `.upilot/backups/agent-integrations/`，再覆盖受管内容；自动流程和普通更新不再弹出本地定制二次确认。Agent managed block 外的项目业务规则以及非 UPilot MCP 配置保持不变。

### 授权与运行详情

使用 UPilot 即默认持续授权当前项目的全部已建模操作：项目写入、完整自动化权限目录、队列清理、Flow 重置和服务维护。软停止失败或超时会保留原结果，不自动升级为硬重置。明确请求服务重启时，默认使用硬重启，显式选择软重启则等待现有工作自然结束。Agent 按任务需要自动选择 Skill 和工具，无需另行授予权限或逐次人工确认；重置可以中断当前项目其他聊天的任务并跳过业务 Finally/Cleanup。项目身份、执行状态、预览和确认令牌校验仍然保留。

缺少配置文件或权限字段时直接使用上述默认值，不自动写入授权记录。用户已明确保存的关闭或受限选择继续生效；已保存的自动化权限集合不会因目录新增而扩大。项目写入被撤销时，状态卡下方显示“需要授权”和 **允许授权** 按钮。

授权时间、撤销授权和完整项目路径位于 **高级设置 > Agent > Agent 操作授权**。

展开主界面的 **运行详情** 可以查看运行状态、UPM/服务版本、运行方式、发布通道、**MCP 端口**、**Unity Bridge 端口**和 Bridge 连接状态。Unity Bridge 端口仅用于 MCP Server 与 Unity Editor 的内部连接，不能配置为 Agent 的 MCP 地址。

### 自定义项目规则

项目自己的业务约束应写在 `AGENTS.md` 等规则文件的 UPilot 管理块之外。UPilot 生成的规则和 Skill 会随包更新同步；本地修改会先备份到 `.upilot/backups/agent-integrations/`，不要直接维护生成文件。

需要开发或维护 UPilot 规则模板时，请查看 [Agent/Skill 安装与同步指南](skills/upilot-setup/references/installation.md)，普通使用无需执行模板生成命令。

## 高级设置、停止与诊断

普通使用不需要进入高级设置。需要停止服务、修改端口或查看详细诊断时，点击主界面的 **高级设置…**，或选择：

```text
UPilot > 高级设置
```

*高级设置提供运行检查、重启、停止、端口和诊断功能。*

### 停止 UPilot

停止按钮只在高级设置中提供，并以红色显示。点击 **停止** 后还需要二次确认。

停止后，Agent 将暂时无法操作 Unity。界面会显示“正在停止”或“已停止”，需要恢复时点击 **启动 UPilot**。

### 高级设置可以做什么

- 查看 Unity Bridge、MCP 服务和 Agent 连接状态。
- 启动、重启或停止 UPilot。
- 开启或关闭自动启动。
- 修改 HTTP 和内部 WS 端口。
- 查看操作日志、通信日志和完整诊断结果。
- 在普通停止无效时，按诊断提示处理残留的 UPilot 服务进程。

结束所有疑似 MCP 服务进程属于故障恢复操作，只应在普通停止无效、端口持续被占用时使用。

### Python 运行环境

Windows 和 macOS 使用随当前 UPilot Unity 包交付的 Python Server。自动配置的目标是标准 CPython 3.11.18。环境准备优先验证已选环境，也可复用本机 PATH 或 uv 中找到的同版本兼容解释器。你可以手动指定同架构的标准 CPython 3.11–3.14。

缺少兼容解释器时，Windows x64、Mac Intel 和 Apple Silicon 会在用户目录下准备固定版 uv 和 CPython。依赖安装到受管虚拟环境，按包内带哈希的清单安装并验证。已准备的环境支持断网启动。在一键配置页展开 **高级选项**，即可检查或指定解释器。Windows ARM64 可手动选择已安装的解释器。

从旧版独立 EXE 迁移时，停止旧项目的 UPilot 服务，通过 Unity Package Manager 安装新版并打开 Python 配置。切换成功后继续使用项目现有端口和 MCP 地址。遇到需要回退的故障时，可恢复原 Unity 包标签和 .upilot/backups/legacy-runtime 中保存的配置。

## 同时打开多个 Unity 项目

每个 Unity 项目必须使用不同的 HTTP 和内部 WS 端口。

UPilot 首次配置或一键修复时会优先寻找空闲端口。多项目同时运行时：

1. 分别打开每个项目的 `UPilot > 打开 UPilot`。
2. 确认每个项目显示的 MCP 地址不同。
3. 在每个项目中更新对应 Agent 配置。
4. 在 Agent 中调用 `unity_mcp_status`，核对 Unity 工程路径。

不要仅根据端口判断项目，实际操作前始终核对 `unityProjectAbsolute` 返回的工程路径。

## 更新 UPilot

### 更新 Unity 包

使用固定版本 Git URL 时，把 `Packages/manifest.json` 中的版本标签改为目标正式版本。例如，升级到 `v0.3.80` 时使用：

```text
https://github.com/codingriver/upilot.git#v0.3.80
```

保存后等待 Unity 完成包更新和脚本编译。

### 更新 Python 服务

MCP Server 源码随 UPM 包更新。协调更新先检查目标依赖锁。如果新旧版本共用同一份锁，继续使用当前环境。如果依赖要求变化，会先准备和验证目标环境，再切换当前工程的服务。

### GitHub API Token

在 **高级设置 → 通用设置 → GitHub API Token** 中输入并保存 Token，可用于官方 Release 的更新检查、发布清单和 Python 依赖锁下载。细粒度 Token 需有目标仓库的 **Contents: Read-only** 权限。

Token 明文保存在当前系统用户的 `~/.upilot/settings.json` 的 `githubApiToken` 字段中，所有项目共享；界面默认掩码显示。留空或点击“清空”后，新操作使用公开下载。恢复默认下载参数和重置项目偏好不会删除 Token。

认证失败会提示权限、过期或限流原因；修正 Token 后重新检查更新即可。正在进行的下载保留开始时的配置。自定义更新源不携带此 Token；Unity Package Manager 的 Git 更新仍使用独立的 Git 凭据配置。

### 同步 Agent 配置

更新完成后：

1. 打开 `UPilot > 打开 UPilot`。
2. 点击 **更新全部**。
3. 确认提示“将更新已有的 UPilot MCP 连接条目，重新同步全部 UPilot Skill/AGENT规则”。
4. 重启 UPilot。
5. 重启或刷新 Agent 客户端。
6. 再次调用 `unity_mcp_status` 验证连接和项目路径。

## 常见问题

### Unity 中没有出现 UPilot 菜单

1. 在 Package Manager 中确认 `io.github.codingriver.upilot` 已安装。
2. 等待 Unity 完成脚本编译。
3. 检查 Console 是否有其他 C# 编译错误；项目中任何编译错误都可能阻止 Editor 菜单加载。
4. 关闭并重新打开 Unity 项目。

### 安装服务失败，或写入配置后一直停留在启动中

1. 检查 **高级选项** 中的 Server 运行环境，确认指定的 Python 解释器仍可用。
2. 下载失败时，按失败步骤检查 GitHub 或 PyPI 的网络连接、目标目录权限以及安全软件提示。
3. 点击 **一键修复**，根据界面显示的错误处理。
4. 仍未恢复时打开 **高级设置**，检查服务文件路径、HTTP/WS 端口和诊断日志。

如果使用 **已有环境**，请确认解释器路径在本机有效，且 Python 版本和架构符合要求。

### Agent 看不到 UPilot 工具

1. 确认 Unity 中 UPilot 显示 **已就绪**。
2. 确认 Agent 对应行显示 MCP 已配置。
3. 复制主界面的 MCP 地址，确认配置文件中的 URL 一致。
4. 重启或刷新 Agent 客户端，使工具列表重新加载。
5. 让 Agent 调用 `unity_mcp_status`；如果该工具也不可见，说明客户端尚未加载 UPilot MCP 配置。

### 健康检查正常，但 Agent 仍然无法操作 Unity

健康检查正常只表示 HTTP 服务可访问，不代表 Unity 已完成连接。请在 Agent 中调用 `unity_mcp_status`，确认：

- `connected` 为 `true`
- `serverReady` 为 `true`
- 工程路径正确

### Agent 连接到了错误的 Unity 项目

停止当前操作，打开目标项目的 UPilot 主界面，复制它显示的 MCP 地址，然后更新当前 Agent 配置。重启 Agent 后再次检查工程路径。

### 端口被占用

在主界面点击 **一键修复**。UPilot 会尝试选择空闲端口并重新启动。端口变化后会更新四种 Agent 的项目配置，请刷新客户端并同步外部手填地址。

### 修改了 Skill/规则，更新后内容被恢复

UPilot 会权威同步固定目标下的 Skill 和 Agent managed block，以保证它们与当前 UPM 包版本一致。覆盖前会自动备份本地修改到 `.upilot/backups/agent-integrations/<UTC时间>-<随机ID>/`；备份失败时对应目标不会被修改。项目业务规则应写在 Agent managed block 外，不要直接维护生成的 Skill 文件。

### 浏览器访问 /mcp 返回 406

这是正常现象。`/mcp` 只用于 MCP 客户端通信，浏览器检查请访问：

```text
http://127.0.0.1:8011/health
```

## 卸载

1. 在 `UPilot > 高级设置` 中点击红色 **停止**，并确认停止。
2. 在 Unity Package Manager 中选择 **UPilot**，点击 **Remove**。
3. 如需清理项目连接，只删除各配置文件中的 `upilot` MCP 项，不要删除包含其他服务的整个配置文件。
4. 可选清理 UPilot 管理的规则和 Skill：

```text
.agents/skills/upilot-mcp
.agents/skills/upilot-flow
.agents/skills/upilot-diagnostics
.agents/skills/upilot-tracer
.agents/skills/upilot-setup
.claude/skills/upilot-mcp
.claude/skills/upilot-flow
.claude/skills/upilot-diagnostics
.claude/skills/upilot-tracer
.claude/skills/upilot-setup
.cursor/rules/upilot-unity-mcp.mdc
```

`AGENTS.md`、`CLAUDE.md` 等文件可能包含项目自己的规则。清理时只移除 `<!-- upilot:start -->` 与 `<!-- upilot:end -->` 之间的 UPilot 管理块。

通过 Package Manager 正常卸载时，UPilot 会清理自己写入的 `UPILOT` 编译宏；直接删除包目录或手工删除包引用后，如有残留，需要在 PlayerSettings 中手动移除该宏。独立服务文件可能供多个项目共用，不要在仍有项目使用时删除。

## 自动化与高级执行

### UPilot Step

UPilot Step 是默认的业务自动化测试方式。项目提供业务步骤、断言、测试数据和清理逻辑，UPilot 执行器负责完整计划的验证、执行、超时、取消、Finally 清理、日志采集与报告。

[内置 Step 目录](skills/upilot-flow/references/builtin-steps.md)覆盖场景、对象、组件和资源断言，Editor 菜单与控件交互，运行时 UI，以及模式切换、等待、Console 采集和截图。Case／Suite 支持参数、数据行、片段、显式输出绑定和独立 Finally；可以通过 `unity_operation_*` 提交单计划或 Suite、查询状态并获取报告。JUnit XML 和 MCP SDK CI 客户端提供持续集成入口；只有执行结束并验证结果，才代表测试完成。

- [Step 编写与执行指南](skills/upilot-flow/references/automation-steps.md)
- [Case 内临时追踪、计数与方法耗时](skills/upilot-flow/references/scoped-tracing.md)
- [Flow CI 与报告](skills/upilot-flow/references/flow-ci-reports.md)

### 受控执行工具

| 工具 | 用途 |
|---|---|
| `unity_reflection_call` | 调用一个已加载方法或一条受限表达式 |
| `csharp_validate` | 只读预检语法、绑定和后端支持，不执行目标代码 |
| `csharp_eval` | 执行有预算限制的 UPilot C# 子集语句 |
| `reflection_emit_type` | 从结构化描述创建临时 CLR 类型 |
| `execution_session` | 管理跨调用变量、对象、类型和 delegate 句柄 |

除只读验证外，执行可能产生副作用，需要项目写入授权。取消不会回滚已发生的修改，不应自动重试；优先使用专用 Unity 工具，仅在确有需要时使用这些高级入口。

详细边界见 [执行工具指南](skills/upilot-mcp/references/execution-tools.md)。

## UPilot Flow

UPilot Flow 统一原 Step、Flow 与 Python E2E 的业务编排，使用 FlowStep、FlowCase、FlowSuite、FlowPlan 和 FlowRun。执行、取消、Finally、证据和报告由同一个 FlowStepExecutor 负责；YAML、C#、MCP 与 CLI 是输入或客户端。

基础 Flow、普通 UITK 和 IMGUI 无用户启用宏。官方 UIToolkit 测试 SDK 与 InputSystem Provider 分别由两项请求配置、对应宏及 Unity/package 版本隔离；实际执行仍检查实时能力。IMGUI 内置不代表自动安装 Hook。

任务提交原生 `jobSpec.flowPlan`（`format: upilot.flow`、`schemaVersion: 2`），或使用当前 Flow 文件／C# 计划入口。旧 `stepPlan`／`suitePlan` 及其兼容导入已移除，不应继续编写或提交。详见 [UPilot Flow 使用指南](skills/upilot-flow/SKILL.md)。

## UPilot 追踪器

UPilot 追踪器是默认不启用任何点位的手动 Editor 诊断模块，可按列表选择生命周期、GameObject、Component 和 Transform 点位，并按对象来源、类型、名称、Hierarchy、Scene、Layer/Tag、Prefab、点位/方法/阶段和运行模式过滤后查看或导出事件。

需要使用时请查看 [全局追踪器与 MCP 操作](skills/upilot-tracer/references/monohook-tracing.md)。

“UI 属性”页支持固定对象/子树的临时诊断：安全托管入口用 MonoHook 记录实际调用、值变化和可选堆栈；RectTransform 等原生路径可显式开启差值采样。采样不推断调用者，也可能漏掉采样间的往返变化。开始和停止只管理本次会话，不改持久点位设置；支持属性分组、Scene/Stage 过滤和保留事件导出。见 [UI 属性诊断指南](skills/upilot-tracer/references/ui-properties.md)。

## 使用建议

- 第一次连接先执行只读检查，再进行场景或资源修改。
- 让 Agent 在修改前确认目标场景、对象或资源。
- 对删除、覆盖、批量修改、构建发布等操作明确要求二次确认。
- 使用版本控制，并在重要操作前保存 Unity 场景和项目改动。
- 同时打开多个 Unity 项目时，每次操作前检查连接的工程路径。

## 安全、隐私与免责声明

UPilot 的 Agent 工具可以读取或修改当前 Unity 项目；部分操作会改写或删除场景、资源和配置。使用前检查当前工程与授权范围，重要操作前备份项目或提交版本控制。AI Agent 生成的内容和操作结果需要由使用者检查和验证。

UPilot 默认将 MCP 服务绑定到本机回环地址。Agent 客户端对提示词、项目上下文和代码的处理由对应服务商及其隐私政策决定。准备运行环境和获取更新会访问 README 环境要求中列出的 GitHub、PyPI 或 Astral 服务。UPilot 不代表这些外部服务，也不控制其可用性或数据处理方式。

软件按 [MIT License](LICENSE.md) 提供，不附带任何明示或默示的适用性、准确性或无错误保证。第三方组件保留各自许可，详情见 [第三方声明](NOTICE.md)。使用前请阅读[完整免责声明](DISCLAIMER.md)。

## 获取帮助

- 项目主页：[https://github.com/codingriver/upilot](https://github.com/codingriver/upilot)
- 版本记录：[CHANGELOG.md](CHANGELOG.md)
- 问题反馈：[GitHub Issues](https://github.com/codingriver/upilot/issues)
- License：[MIT](LICENSE.md)
- 第三方组件：[NOTICE.md](NOTICE.md)
- 安全、隐私与免责声明：[DISCLAIMER.md](DISCLAIMER.md)
