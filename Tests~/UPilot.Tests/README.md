# UPilot 共享测试包

本目录是仓库内部的本地 UPM 测试包 `io.github.codingriver.upilot.tests`，由
`../UPilotTest`（默认验收工程）和 `../UPilotTest2022`（Unity 2022.3 兼容工程）共享。
测试源码、Flow 用例、专用 Step、夹具及固定素材统一维护在本包。
工程仅承载 Unity 版本、工程设置、依赖配置和运行产物。

## 预期失败夹具与普通冒烟

Flow Runner 的负向 Case 统一声明 `expectedErrorCodes`。失败和超时均按主错误及全部附加错误码匹配，
框架资源已释放、报告完成且无取消或执行器故障时，验收结果为 Succeeded，界面显示“通过（符合预期）”。
原始 Step／Case 的失败、超时、清理及证据状态保持。

- Busy／RunnerPause 的故意业务失败、普通 Case／Step 超时均声明对应错误码。
- `finally-budget-cleanup-timeout`、`finally-budget-finally-cleanup` 声明 `STEP_CLEANUP_TIMEOUT`。
- `finally-budget-finally-step` 声明 `STEP_TIMEOUT`，`finally-budget-finally-total` 声明 `FLOW_FINALLY_TIMEOUT`。
- `finally-budget-shutdown-cleanup` 同时声明 `FLOW_CASE_TIMEOUT` 和 `FLOW_FINALLY_TIMEOUT`，不能遗漏附加故障。

这些夹具匹配后按通过统计；清理／证据 Unverified 仍留在原始 Case 报告，框架资源未确认释放或报告未完成时不会通过。
匹配不代替后续步骤跳过、资源释放与执行器准入等契约断言，也不放行不匹配的额外错误。

业务失败、业务清理未核验和技术资源未释放是不同结果，应分别查看报告。

## Flow Runner 日常冒烟（4 个执行项）

在共享来源根选择 **冒烟**，再勾选要运行的行。以下四个 `tier: 2000` 执行项不需要键盘输入或打开 Console 窗口：

| Selection | 核对的行为 |
| --- | --- |
| `scene-loaded/default` | 打开验收场景，核对加载状态和 SceneAsset 类型；Runner 契约另查同一 Suite 未选行不被带入。 |
| `case_inputs` | 生产者用本行输入生成 `received:ready` 回执；下游绑定实际发布的字符串断言，不依赖恒为真的成功标志。 |
| `file_workspace` | 展开已注册测试包内的 StepGroup，在 EditMode 匹配 Prepare；独立读取工作区文件，Finally 释放后核对同一路径消失。 |
| `console_query` | 写入本 Case 唯一标记，核对会话、完整扫描、命中一次和不存在标记的零匹配。 |

常规回归覆盖上述冒烟项，具体测试项及其分层见[原生 Flow 用例中的 Suite 定义](Tests/Flow/)。`asset-identity/default` 的断言已纳入 `scene-loaded/default`；UI 自动化常规回归含 4 个套件、10 项，全量 22 项。IMGUI 通用保存、原生表单、指针滚动和焦点键盘集中在 IMGUI-Editor 套件。派生 Job 保留固定 CI 身份。强焦点项与日志冒烟分开，在预留桌面串行运行。

## 基础 UI 回归

在 **UPilot → Flow Runner** 中选择目录 `Packages/io.github.codingriver.upilot.tests/Tests/Flow`。首次使用或套件有新增、移动、删除时，点击 **扫描用例** 重建清单。下拉菜单中的 **刷新** 只重读已知文件。若看到旧路径 `Cases/EditorUI/editor-toolkit.flow.json` 或 `Suites/editor-*.flow.json` 报文件缺失，重新扫描后从下表选择新套件。

在 Flow Runner 的常规回归中选择 **UGUI** 或 **UI Toolkit**。先保存已有场景，在稳定 EditMode 开始，运行时行会打开共享验收场景。保留可见的 Game 视图，编辑器输入测试独占桌面。高亮目标套件或测试项后，确认执行范围再运行。

| 分组 | 主套件 | 执行方式 |
| --- | --- | --- |
| UGUI | [UGUI](Tests/Flow/Suites/UGUI/UGUI.flow.json) | 常规 2 项，先验证编辑器布局，再进入 PlayMode 检查同一界面的四个页签。按需 4 项，覆盖布局重名和缺失、TMP、无效果点击 |
| UI Toolkit | [UIToolkit-Runtime](Tests/Flow/Suites/UIToolkit/UIToolkit-Runtime.flow.json) | 常规 1 项，使用同一 UIDocument 的四个页签。按需 2 项，覆盖 RenderTexture 面板和无效果点击 |
| UI Toolkit | [UIToolkit-Editor](Tests/Flow/Suites/UIToolkit/UIToolkit-Editor.flow.json) | 5 项常规回归和 4 项按需验证。普通操作和显式焦点共用带页签的测试窗口，真实跨窗拖放使用独立目标窗口 |
| IMGUI | [IMGUI-Editor](Tests/Flow/Suites/IMGUI/IMGUI-Editor.flow.json) | 2 项常规回归和 2 项按需验证。原生表单、指针和键盘共用同一窗口实例，覆盖 15 种原生 Step。通用保存从菜单打开同一窗口类型 |

四个套件共 10 项常规回归、22 项全量验证。UGUI 布局要求 UGUI Layout 插件已启用且空闲。全量运行 UGUI 时先完成 3 项布局测试，再执行 3 项独立的运行时用例。每个运行时用例各进出一次 PlayMode。旧的 UGUI-Runtime 和各独立专项已合并，迁移后请使用 **扫描用例** 重新发现来源。详见[能力清单、专项条件和验收记录](UI-Automation-Coverage.md)。

UITK 编辑器表单用 `strategy: set` 一次写入整串，并验证保存和零按键。两个编辑器套件各有一次显式焦点 Step，用于专门的焦点和按键验证。运行时表单页签集中覆盖 `set`、`focus_set` 和需要真实按键的失焦恢复。

`runtime-ui.job.json` 顺序执行 UGUI 布局正例和两个运行时主 Case。`editor-toolkit.job.json` 和 `editor-imgui.job.json` 分别执行 5 项和 2 项编辑器常规回归。在本包根执行 `python Tests/Flow/Jobs/build_ui_jobs.py` 更新派生 Job，加 `--check` 检查一致性。完整的 UIToolkit-Editor 验收从全量视图选取全部 9 项，并使用 Unity 6000.3、UI Test Framework 6.3 和 Input System 1.19。

学习 Flow 时可直接查看上表的正式测试套件。按内置 Step、目标类型和驱动查找对应测试项见[能力与测试项对照](UI-Automation-Coverage.md#能力与测试项对照)。CSV 和 JSON 的行展开、字节冻结和路径解析由 [Flow 导入契约测试](Tests/Editor/SampleContracts/UPilotFlow.UnifiedImportTests.cs) 验证。出现跨窗拖放专项问题时，可定向选择[模块边界契约](Tests/Fixtures/Flow/editor-cross-window-drop-contracts.flow.json)。

## Prepare / StepGroup 定向验收

Runner 套件 `Tests/Flow/Suites/prepare-acceptance.flow.yaml` 属于「流程编排」，在共享扫描根即可发现：
`cold`（含中间入口）、`warm`（含 Capture）和 `repeat`（含参数绑定、动态输出）属常规回归，`reload` 仅全量。
配套的 5 份独立计划和 11 份步骤组（含循环引用等反例）分别在 `Tests/Fixtures/Flow/PrepareAcceptance/Plans/`
和 `StepGroups/`，不作为 Runner 套件扫描。它们使用已注册测试包路径，无需复制到工程 `Assets`。
下面的 8 项 `PrepareSmoke` 是独立的 CI 冒烟入口，不由这个 4 项套件替代。

## Prepare / StepGroup 冒烟

`Tests~/SmokeTests.json` 的 Flow 层包含两个独立完整计划：原生 YAML 基础 8 项、
Prepare / StepGroup 专项 8 项。通过既有官方 Flow CI 客户端依次提交；前一计划的业务、
清理、报告和证据未确认通过时，停止后续提交。

从 UPilot 仓库根运行全部 Flow 冒烟：

```powershell
upilotserver~/.venv/Scripts/python.exe upilotserver~/scripts/run_smoke_tests.py --layer flow --port 8011 --budget 900
```

只运行新增专项：

```powershell
upilotserver~/.venv/Scripts/python.exe upilotserver~/scripts/run_smoke_tests.py --layer flow --flow-module flow.prepare.stepgroup --port 8011 --budget 300
```

专项源为 `Tests/Fixtures/Flow/PrepareSmoke/PrepareSmoke.plan.yaml`，公共 JSON/YAML
StepGroup 与它放在同一目录。`.plan.yaml` 是需要源夹具准备的模板，不参与 Runner 普通
`.flow.yaml` 扫描。入口将公共组短暂放入规范工程唯一的
`Assets/UPilotTestWorkspace/FlowPrepareSmoke-*` 子目录，替换模板路径后通过官方原生导入，
导入完成即删除临时目录，之后执行与 Reload 只使用已冻结计划。长期源文件只维护在本包。

覆盖冷/热/中间入口、未标记必做节点、重复组输出隔离、Case 输入、动态输出绑定、真实 Capture、
PlayMode/Finally 退出和 Reload 后的 Prepare 报告。清单 `prepareReports` 是固定报告期望，
缺失匹配、跳过或未检查记录会失败。`--resume <ci-result.json>` 只观察原运行，不重放 Start，
也不继续其它模块。

2026-11-10 定向结果：16/16 符合预期（包含原有 1 项预期失败），Operation 耗时合计
47.501 秒；新增专项 31.741 秒。9 项 Python 定向检查通过。
范围和运行身份见 [验收记录](../../Documentation~/Flow-Prepare-Smoke-2026-11-10/README.md)。

2026-11-06 目录统一：原 `Assets/UPilotAcceptance`、`Assets/Tests/UPilot`、
`Assets/Examples` 的内部测试内容已迁入本包。当前包含 220 个 C#、23 个 asmdef、
17 个 Flow JSON 和 11 个 Flow YAML（文件数不等于测试项数）。

```text
Tests/
  Editor/                 # Core、Integration、Optional、SampleContracts
  PlayMode/               # 通用与 RuntimeUI 回归
  SelectionA/, SelectionB/# 跨程序集同名测试选择合同
  Flow/
    Cases/                # Core、EditorUI、RuntimeUI、Reload、Examples
    Suites/               # UGUI、UIToolkit 与 NativeSmoke 等组合计划
    StepGroups/           # 两个运行时套件的页签和专项步骤
    Steps/Editor/         # Common、DeferredCompile、ReportStorage
    Jobs/                 # 保留已有独立调用配置与负向场景
  Fixtures/
    Runtime/              # Common、RuntimeUI/UGUI/TMP
    Editor/               # Common、UIToolkit、UGUILayout、Examples
    Assets/               # Scenes、UI；UI/Resources 保持资源加载语义
```

两个工程的 Flow Runner 来源根为
`Packages/io.github.codingriver.upilot.tests/Tests/Flow`。
包内固定资源只读。生成场景与常规工作区使用 `Assets/UPilotTestWorkspace`，跨窗专项只在 `Assets/UPilot-Flow-CrossWindow.txt` 未被占用时创建测试载荷。

编译探针及报告继续使用各自既有的工程专属输出路径。创建、断言、清理由所属夹具负责。

能力过滤使用现有产品 Provider 合同：Unity 内置版本符号 + asmdef `versionDefines`
和 `defineConstraints` + 项目既有 Provider 开关。版本宏是程序集范围，不向项目全局导出。
UITK 官方 SDK、Input System、UGUI、TMP 及 Newtonsoft 均按各自实际依赖过滤；
不为运行测试自动安装依赖或开启 Provider。Common 验收 Step 目前使用 Newtonsoft，
缺少此依赖时该程序集排除，通用 Core/Integration 测试仍可用。
JSON/YAML 仍由现有 Flow 来源验证、Provider 能力检查及运行准入给出可执行性与原因，
不支持的文件不会因为位于包内而获得能力；显式选择失败不能计为通过。

详见 [目录规划](../../Documentation~/UPilot-Tests-Unified-Layout-Plan.md)、
[本次实施结果](../../Documentation~/UPilot-Tests-Unified-Layout-Results.md)
及 [逐文件迁移审计](../../Documentation~/UPilot-Tests-Unified-Layout-Audit.json)。

2026-11-02：M 类兼容退出改造统一使用当前 FlowPlan、YAML 导入和 Operation 合同，
不迁移旧配置、协议或历史活动任务。发布示例与主工程副本均从 150 份缩至 10 份，
保留的当前 C# 合同测试与业务 YAML 分工维护；数量、定向验证与未覆盖范围见
[M 类交付记录](../../Documentation~/Compatibility-Retirement-M-Delivery-2026-11-02.md)。
固定冒烟清单已改为当前 YAML 导入测试。历史通过记录不覆盖本次后续修改。

以下为历史迁移与程序集收敛记录，历史数量／通过项不代表当前完整回归结果。

2026-11-01 当时的收敛结果：`UPilot.Editor.Tests`、`UPilot.Flow.Core.Tests`、
`UPilot.Flow.Tests` 各保留 **30 项**。全仓自有测试 **409 项**（Unity 379、Python 30）。
固定清单 `Tests~/SmokeTests.json` 包含 **131 项**：Python 30、EditMode 95、PlayMode 6，
已全部通过，零失败／跳过；规范工程关联编译 0 错误、0 警告。保留数量与实际冒烟执行数量分开统计。
从仓库根运行 `upilotserver~/.venv/Scripts/python.exe upilotserver~/scripts/run_smoke_tests.py`。
详细保留清单、覆盖缩减、未解决问题与证据见
[当时报告](../../Documentation~/Python-Smoke-Consolidation-2026-11-01/README.md)。
Python 30 项为最新执行，Unity 101 项沿用相同选择且代码未变的本轮已通过证据。
共享包 MonoScript 绑定仍待定位，Camera 冒烟仅使用原生组件，不证明自定义脚本持久化已修复。

两个工程的 `Packages/manifest.json` 都通过以下依赖加载本目录：

```json
{
  "dependencies": {
    "io.github.codingriver.upilot.tests": "file:../../UPilot.Tests"
  },
  "testables": ["io.github.codingriver.upilot.tests"]
}
```

这是配置片段，合并时须保留工程的其他依赖和 `testables`。相对路径基于工程的
`Packages` 目录。两个工程继续显式引用本地生产包，并各自固定 Unity Test Framework
版本；测试包声明的生产包 `0.3.67` 和 UTF `1.4.6` 是依赖基线，不要求随产品发布同步改号。
测试包 `0.1.0` 是独立的内部版本，不进入产品发布版本维护流程。

下文目录数量为 2026-10-31 历史记录，当前布局以本页开头及迁移审计为准。

迁入的 365 个 C# 文件及原有 `.meta` GUID 保留；迁移另增一个包含两项
程序集归属检查的测试文件。2026-10-31 程序集收敛（见
`Documentation~/Flow-Test-Consolidation-Plan.md` 与
`Documentation~/Flow-Test-Consolidation-Mapping.md`）后 asmdef 由 20 个减为 12 个：
四个纯核心测试并入 `UPilot.Flow.Core.Tests`（保持 `noEngineReferences`），
五个普通 Editor 来源并入 `UPilot.Editor.Tests`（不带入可选 SDK 版本约束），
官方 SDK 测试对共享夹具的引用改为 `UPilot.Editor.Tests`，退役程序集的
`InternalsVisibleTo` 条目已删除。可选 UI Test Framework、Input System 及 Unity 版本限制继续由现有 asmdef
和源码宏控制；Unity 2022 不需要为本次迁移安装这些可选 SDK。

生产包的 `Editor/Flow/TestFramework` 是 Flow 的产品适配功能，保留在生产包。
`Samples~/` 仍保留面向用户的公开示例；原 canonical 工程中的内部副本、验收素材
已在 2026-11-06 归入本包。历史 Sample 结果保留原有证据语义。Python 测试仍在 `upilotserver~/tests`。安装与 Skill 同步验收通过后，
按用户要求移除了相关测试源和共享 fixture；历史验收报告保留。`History/` 归档保持历史语义。

包根原 `Tests/` 已移除。新增内部回归请放入本包相应目录，不在生产包重建测试目录，
也不复制到两个工程的 `Assets`。生产包不得引用本包的测试程序集。

验证遵循仓库根 `AGENTS.md`：先核验目标工程的绝对路径，再使用官方 WriteBatch 和
Unity Test Runner 工具。默认运行最窄定向用例；迁移不授权全量回归或服务重启。
迁移验收证据位于各工程 `Log/P0P1/tests-package-*.json`。

2026-10-31 迁移验证结果：

| 工程 / Unity | 最终关联编译 | 定向 EditMode | 包边界最终复验 |
| --- | --- | --- | --- |
| UPilotTest / 6000.4.0f1 | 通过，0 编译错误 | 11/11 | 2/2 |
| UPilotTest2022 / 2022.3.62f2 | 通过，0 编译错误 | 11/11 | 2/2 |

所有测试运行均取得权威终态，清理成功且无未释放资源；Python golden contract
相关定向检查 2/2 通过。未运行全量 EditMode、PlayMode 或历史 45 项 Sample 验收。
首次包解析覆盖了迁移 WriteBatch 的关联证据，原批次按中止保留，不计为通过；
新增包边界回归及其最终调整均各自登记新批次，最终批次取得关联与错误验证。
各工程的 `Log/P0P1/tests-package-move-summary.json` 记录原始批次、编译、运行 ID
及证据文件的大小与 SHA256。

2026-10-31 程序集收敛验证结果（详见 `Documentation~/Flow-Test-Consolidation-Mapping.md` 附录 C）：

| 工程 / Unity | 合并后编译 | 定向回归 | 说明 |
| --- | --- | --- | --- |
| UPilotTest / 6000.4.0f1 | 历史 verified，0 错误（wb-85e89fc7…） | 历史日志手工汇总 1703 个通过项，未经逐叶去重，部分缺 runGuid | 另有 `FlowV2OwnerBoundaryTests` 155/169，14 项失败；不能据此声明完整回归通过 |
| UPilotTest2022 / 2022.3.62f2 | verified，0 错误（wb-f2dfc294…） | 18/18 fixture，447/447 叶 | 原版本门槛测试（Logging/OutputPaths/兼容身份/退役守卫）在 2022 可发现并通过，约束未外溢 |

未运行：UPilot.Editor.Tests 其余既有 fixture、PlayMode、全量 EditMode 与 45 项历史 Sample。历史发现数量、静态特性数和实际通过叶数分别记录，不能互相替代。

后续修复以 `Documentation~/Flow-Test-Consolidation-Remediation-Plan.md` 为实施规范，实际证据见
`Documentation~/Flow-Test-Consolidation-Remediation-Results.md`。基础 Flow 不使用旧总开关；
UITK／Input System 测试与对应生产 provider 采用独立能力宏及实际版本、包依赖条件。
配置通过现有 Provider Settings API 预览、保存、读回，核对实际 Build Target；
不存在为本次修复另设“Editor 符号组”的要求。Input System 的好友程序集声明原已存在。

需要调用方窗口的 YAML 位于 `Samples~/UPilotFlow/Yaml/FixtureCases/`，由具名 C# 宿主入口执行；
普通目录发现不会收录这些文件。两个 YAML 试点真实对照通过后，重复登录业务编排已删除，
输入／断言及等待大测试已拆成焦点身份、禁用状态、原生等待和 toast 等待四个独立 C# 探针。
事件、异步及资源清理等内部合同继续保留 C#。必要宏矩阵现已完成，四配置普通发现均为
同一 277 叶、SDK 发现为 0／17／25／42；原组合及独立宏已落盘。R6 原 8/8 与另组
条件循环／CSV 2/2 分别记录。两版本共享回归各 26/26；新版 Sample 仅在主工程验证。
完整身份与限制见实施记录及 Completion-Audit，不代表全量验收通过。

用户于 2026-11-01 选择暂不重开 Unity；首次离线交接历史保留。最终离线审计及 6 份精确选集保存到
`Documentation~/Flow-Test-Consolidation-Offline-Audit.json` 及
`Documentation~/Flow-Test-Consolidation-Acceptance/`。该审计核验原 366 个 C# GUID、移动 metadata、
程序集图、当前源码哈希和证据引用；本次整理不启动 Unity；宏矩阵通过依据另存的权威编译与原生 run，而非静态审计本身。
