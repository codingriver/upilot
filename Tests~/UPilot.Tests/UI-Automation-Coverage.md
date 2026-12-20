# Flow UI 自动化验收

## 执行契约

两个工程共用本包。Runner 从 Packages/io.github.codingriver.upilot.tests/Tests/Flow 扫描原生 v2 来源。UGUI 和 UI Toolkit 各有一个运行时主 Case，每次只进出一次 PlayMode。主界面有四个共享页签，每个页签首次通过真实点击进入。页内场景由夹具复位，随后核对基线、执行动作、读取独立接收者。发生硬失败时直接进入 Finally。普通编辑器用例共享各自套件的主窗口。布局、反例和特殊驱动各有独立 Case，缺少依赖时套件无法完整通过。

测试包工厂只装卸临时对象、保存并恢复环境、提供原对象标识。输入、场景切换、布局操作和业务断言由内置 Step 执行。不得接管同名资源、预存窗口或用户的未保存场景。清理必须核验原运行和对象身份，等待延迟销毁完成后恢复 runInBackground，保留清理未验证和原始失败。

## 内置数据流

- upilot.method_call 保持公开静态同步、参数签名、写授权、执行一次和原期限。允许返回 System.String[]，保留 value、returnType。非空引用的字符串额外发布 stringValue，不含 null 元素的字符串数组发布 stringArrayValue，均为原生 JSON 类型。空数组合法。null 数组或包含 null 的数组不发布强类型字段。数组不支持 expected、op 或 tolerance。沿用内联编码和 Flow 大小上限。
- upilot.ugui.resolve_targets 只在已启用的布局插件和 EditMode 中使用。按 scenePath、sceneHandle 或 sceneGuid 和 1–200 个精确 hierarchyPaths，使用现有场景选择器查找同一普通场景的 RectTransform。按输入顺序发布 targetIds，单个目标同时发布 targetId。无效路径、缺失、重复、歧义、失效或非矩形目标均失败，不发布部分结果。不修改 Selection，不创建对象或打开场景。不得替换失效的原始 ID。
- 布局夹具使用自有 Additive 临时场景，通过工厂返回场景句柄和直接对象 ID，分别验证两条绑定路径。检查预览无写入、原计划提交、独立矩形读回、离屏截图和释放。无自动安装、启用或改写工程偏好。

## 从 Runner 开始

来源根为 `Packages/io.github.codingriver.upilot.tests/Tests/Flow`。在常规回归下选择下表四个套件，共 10 项。全量视图共 22 项。先保存工作并留出桌面，不要在键鼠或焦点用例执行时切换窗口。两个运行时主套件都用共享的 [验收场景](Tests/Fixtures/Assets/Scenes/upilot-acceptance.unity)，控件树在进入 PlayMode 后创建。退出后仍停留在验收场景。各专项在全量视图单选，先核对当前工程的运行时后端、插件开关、版本和驱动。

[UIToolkit-Editor](Tests/Flow/Suites/UIToolkit/UIToolkit-Editor.flow.json) 包含 5 项常规回归和 4 项按需验证，以实际控件回读、原运行报告及资源释放核对能力。表单、字段、指针、跨窗拖放源、普通截图和显式焦点共用带页签的主窗口。跨窗拖放保留独立接收窗口，官方菜单、组合输入和失败截图使用各自的夹具。完整运行使用 Unity 6000.3、UI Test Framework 6.3 和 Input System 1.19。

| 套件 | 常规回归 | 按需 | 全量 |
| --- | --- | --- | --- |
| [UGUI](Tests/Flow/Suites/UGUI/UGUI.flow.json) | 编辑器布局、Overlay 运行时四个页签、Camera 与 World Space 投放 | 路径重名、路径缺失、TMP、无效果点击 | 6 |
| [UIToolkit-Runtime](Tests/Flow/Suites/UIToolkit/UIToolkit-Runtime.flow.json) | 屏幕 UIDocument 四个页签、同 Panel 跨文档投放 | RenderTexture 面板、无效果点击 | 3 |
| [UIToolkit-Editor](Tests/Flow/Suites/UIToolkit/UIToolkit-Editor.flow.json) | 表单、字段、指针、跨窗、截图 | 官方菜单、组合输入、显式焦点、失败截图 | 9 |
| [IMGUI-Editor](Tests/Flow/Suites/IMGUI/IMGUI-Editor.flow.json) | 通用保存、原生表单 | 指针滚动、焦点键盘 | 4 |

IMGUI 的原生表单、指针滚动和焦点键盘共用同一个窗口实例。每项开始时复位控件及 GUI 控件焦点，键盘用例显式聚焦一次。原生表单按字段整串输入，通过原生键鼠选择下拉项，并回读 Generate 和 Reset。指针用例检查悬停、右击、双击计数和滚动位置。键盘用例检查单键与组合键。这三项覆盖全部 15 种专用 Step。通用保存独立从真实菜单打开同一窗口类型，核对整串替换、追加及保存次数。

UGUI 依次运行所选的 `ugui/layout`、`ambiguous`、`missing`、`ugui/runtime`、`tmp/tmp` 和 `ugui/negative`。前三项在 EditMode 中要求布局插件启用且空闲，分别关闭自有场景。后续每个运行时 Case 独立进出 PlayMode，TMP 要求对应适配器和字体资源。UI Toolkit 运行时依次执行 `uitoolkit/runtime`、`uitoolkit/texture`、`uitoolkit/negative`，纹理面板复用表单页签的输入场景。

布局反例分别要求 `STEP_TARGET_AMBIGUOUS` 和 `STEP_OBJECT_NOT_FOUND`，两种运行时无效果点击反例均要求 `RUNTIME_UI_ASSERT_FAILED`。所有反例都要匹配完整错误集合，并核对原始报告和清理。下文旧套件名称仅用于关联历史验收记录。

## 能力与测试项对照

表中的测试项属于四个正式套件。用例展示代表性的业务操作、目标类型和驱动。相同 Step 的参数取值组合、故障注入和版本边界由专项测试补充。注册目录表示当前工程可以校验这些 Step，实际执行和原始回执见验收记录。

### UGUI 与 UI Toolkit 运行时

| 内置 Step 或能力 | UGUI 测试项 | UI Toolkit 测试项 | 使用条件与边界 |
| --- | --- | --- | --- |
| `runtime_ui_wait`、`runtime_ui_assert` | `ugui/runtime/default` 的 states、values、viewport、position 等场景 | `uitoolkit/runtime/default` 的对应场景 | 真实目标及其可见、启用、焦点、编辑文本、提交值、视口和滚动状态。使用各控件支持的值类型。 |
| `runtime_ui_click`、`runtime_ui_input` | `ugui/runtime/default` 的 click、input、fast-input、focus 场景。TMP 用 `tmp/tmp/default` | `uitoolkit/runtime/default` 的对应场景。RenderTexture 用 `uitoolkit/texture/default` | `set` 覆盖整串替换、追加和清空，`focus_set` 覆盖表单写入和保存，`keyboard` 覆盖中途失焦恢复及 UITK 延迟字段提交。 |
| `runtime_ui_drag` | `ugui/runtime/default` 的 drag、values 页及末尾附加的 Camera Canvas、World Space Canvas 投放 | `uitoolkit/runtime/default` 的 drag 页及末尾同一 Panel 跨两个 UIDocument 投放 | UGUI 使用 Display 0，非 Overlay 画布需要有效相机。UITK 跨文档需要共享实际 Panel，跨 Panel 投放不支持。 |
| `runtime_ui_swipe`、`runtime_ui_scroll`、`runtime_ui_scroll_to` | `ugui/runtime/default` 的 swipe、wheel、horizontal、position、viewport 页 | `uitoolkit/runtime/default` 的对应页 | UGUI 使用 ScrollRect，UITK 使用 ScrollView。支持归一化位置及已实例化子项定位。滚动定位和指针输入分别回读。 |
| `runtime_ui_long_press`、`runtime_ui_double_click` | `ugui/runtime/default` 的 hold、double 页 | `uitoolkit/runtime/default` 的对应页 | 单指针，验证详情与双击顺序。TMP 适配器仅用于点击、输入和支持的状态观察。 |
| 无效果点击与业务判定 | `ugui/negative/default` | `uitoolkit/negative/default` | 输入派发和保存结果分别断言，预期失败匹配原错误集合。 |
| `ugui.resolve_targets`、`ugui.preview`、`ugui.apply`、`ugui.assert_rect`、`ugui.capture` | `ugui/layout/default`，路径反例 `ambiguous/default`、`missing/default` | — | UGUI Layout 插件启用，EditMode 验证两种目标绑定、预览、提交、矩形回读和截图。 |

本表 Step 名省略 `upilot.`。运行时 Step 需要稳定 PlayMode。取消、遮挡、失焦重获、控件替换、鼠标捕获冲突和时序边界可参照 [PlayMode 专项](Tests/PlayMode/RuntimeUI)。公开适用条件和参数见 [运行时 UI 契约](../../skills/upilot-flow/references/flow-runtime-ui.md)。

### UI Toolkit 编辑器

以下 50 个专用 Step 均属于 `upilot.flow.ui.`。每个 Step 在表中列出一个便于定位的测试项。

| 测试项 | 专用 Step | 关键区别与共享 Step |
| --- | --- | --- |
| `form/default` | `click`、`wait_for_element`、`probe_exists`、`assert_enabled`、`assert_disabled`、`assert_visible`、`assert_not_visible`、`assert_property`、`assert_text`、`assert_value`、`toggle_foldout`、`type_text_fast` | 复合选择器、强类型赋值和独立回读。另验证 `editor_input` 的 `set` 策略、具名 `editor_click`、`editor_assert`、`editor_wait`。 |
| `fields/default` | `assert_bound_value`、`assert_text_contains`、`click_popup_item`、`close_tab`、`drag_reorder`、`drag_scroller`、`page_scroller`、`resize_column`、`select_list_item`、`select_option`、`select_tab`、`select_tree_item`、`set_bound_value`、`set_slider`、`set_split_view_size`、`set_value`、`sort_column`、`toggle_mask_option` | 核对实际字段、集合顺序、列宽与分栏，包含浮点、整数和范围滑块。 |
| `pointer/default` | `double_click`、`drag`、`execute_command`、`hover`、`navigate_breadcrumb`、`read_breadcrumbs`、`scroll`、`validate_command` | 普通 UI Toolkit 合成驱动，验证原目标的指针和命令回执。 |
| `cross-window/default` | — | 通用 `editor_drag_drop` 同时验证接受和拒绝。载荷类别、失效和回执边界见[跨窗拖放专项](Tests/Fixtures/Flow/editor-cross-window-drop-contracts.flow.json)。 |
| `fixture/default`、`failure-snapshot/default` | `screenshot` | 另覆盖显式 `fast_capture`、失败路径的 `flow.failure_snapshot` 和附件回读。 |
| `menus-commands/default` | `assert_menu_item`、`assert_menu_item_disabled`、`menu_item`、`open_context_menu`、`open_popup_menu`、`select_context_menu_item`、`select_popup_menu_item` | 官方驱动下分别验证分步与组合菜单入口，另验证官方指针拖动。 |
| `official-input/default` | `press_key`、`type_text`、`press_key_combination` | Input System 设备提交、文本回读及组合键回执。`type_text` 按当前选择区输入，本项使用空输入框。滚轮使用官方 UI Toolkit 驱动。 |
| `ensure-focus-toolkit/default` | `focus` | 一次显式聚焦，另覆盖具名的 `editor_keypress`、`editor_scroll`。通用 `ensure_focus` 的独立契约见[焦点专项](Tests/Editor/Integration/FlowEnsureFocusTests.cs)。 |

普通 UI Toolkit 驱动可独立使用。官方菜单与官方事件需要与 Unity 匹配的 UI Test Framework。组合驱动额外需要已启用的 Input System 1.19。选择器支持范围和特殊参数以[内置 Step 文档](../../skills/upilot-flow/references/builtin-steps.md)为准。

### IMGUI 编辑器

| 测试项 | 专用 Step（前缀 `upilot.flow.ui.`） | 关键路径 |
| --- | --- | --- |
| `save/default` | — | `editor_menu_execute` 打开窗口，通用具名查找、`editor_input` 替换及追加、`editor_click` 保存，核对结果和次数。 |
| `form/default` | `imgui_wait`、`imgui_assert_visible`、`imgui_type`、`imgui_assert_value`、`imgui_read_value`、`imgui_select_option`、`imgui_click`、`imgui_assert_text` | 文本框、文本区、开关、滑块、标签、按钮及下拉框。原生键鼠选择和显式 `field_name` 分别回读，读取输出由后续 Step 消费。 |
| `pointer/default` | `imgui_hover`、`imgui_right_click`、`imgui_double_click`、`imgui_scroll` | 核对悬停、右键、真实双击计数与滚动位置。 |
| `keyboard/default` | `imgui_focus`、`imgui_press_key`、`imgui_press_key_combination` | 一次显式聚焦，通过 `gui(focused)` 回读目标，核对单键与组合键。 |

IMGUI 的整串文本是一次 Flow Step 请求，底层仍提交 IMGUI 字符事件。具名通用动作依赖窗口提供可验证的控件绑定，原生选择器依赖当前 OnGUI 和原宿主。IMGUI 不提供 UITK 式属性直写文本。

## 2026-12-18 · 共享测试界面验收

Unity `6000.3.30f1`，UI Test Framework `6.3.0`，Input System `1.19.0`。四个套件按全量选择串行执行，22/22 项通过。四轮均确认报告写入、证据核验和资源清理，预期失败均匹配原错误码。

| 套件 | 通过 | 实际成功的专用 Step | Operation | 原始报告目录 |
| --- | --- | --- | --- | --- |
| UGUI | 6/6 | 10 个运行时 Step 和 5 个布局 Step | `op-0c8306ea-f933-4507-9805-a711c8883993` | `Flow-2026-12-18_13-39-39` |
| UIToolkit-Runtime | 3/3 | 10 个运行时 Step | `op-159c1126-a338-46ec-9680-bb8a50287b13` | `Flow-2026-12-18_13-37-03` |
| UIToolkit-Editor | 9/9 | 50 个专用 Step | `op-8a51e83e-3d0f-4e4f-9e1d-045f63df3a45` | `Flow-2026-12-18_13-33-17` |
| IMGUI-Editor | 4/4 | 15 个专用 Step | `op-8599bf85-8eae-4c67-8505-474cb2d15c97` | `Flow-2026-12-18_13-35-52` |

原始目录位于 `Tests~/UPilotTest/Logs/UPilot/Flow/Runs`。两个运行时主用例各点击四个页签，核对 11 次页内场景复位。UGUI 主用例执行 5 次文本输入，UI Toolkit 执行 6 次。两个编辑器套件各执行一次显式焦点 Step。UITK 普通夹具与 IMGUI 原生夹具的创建和关闭回执各指向同一窗口。

增量编译批次 `wb-1b30fef5-9873-4feb-b975-dd30ccdb1d32` 核验通过，错误数为 0。EditMode `366cae76-ace5-46f2-b1b3-98a7b3be7dd0` 通过 9/9，覆盖四个套件的契约及 Runner 的扫描、刷新、重开和预览。四份来源通过 Unity Flow 校验，共享来源检查通过 126 份文件，派生 Job 一致性检查通过。

验收开始时旧 Unity 实例无响应，随后在同一工程的可用 6.3 实例上继续。Unity Flow 校验发现 IMGUI 的三个重置步骤重复使用节点 ID，改为每个用例的唯一 ID 后通过复验。UGUI 首次提交在校验阶段返回 `FLOW_BUDGET_TOO_SMALL`，按原套件的 7200 秒预算修正本地验收 Job 后通过。

## 2026-12-18 · 四套件能力验收

Unity `6000.3.30f1`，UI Test Framework `6.3.0`，Input System `1.19.0`。按四个套件分别执行全量选择，合计 22/22 项通过。各轮报告、证据与清理均已核验，预期失败匹配了对应错误码。

| 套件 | 通过 | 实际成功的专用 Step | Operation | 原始报告目录 |
| --- | --- | --- | --- | --- |
| UGUI | 6/6 | 10 个运行时 Step 和 5 个布局 Step | `op-b87d9e92-ddfa-45a2-9a5b-5af6fdc2ca7b` | `Flow-2026-12-18_11-23-01` |
| UIToolkit-Runtime | 3/3 | 10 个运行时 Step | `op-57b159dc-4abb-49c9-98bf-9cff87106c71` | `Flow-2026-12-18_11-08-23` |
| UIToolkit-Editor | 9/9 | 50 个专用 Step | `op-33ccacd8-48bc-4140-a9dc-61817948114b` | `Flow-2026-12-18_11-00-30` |
| IMGUI-Editor | 4/4 | 15 个专用 Step | `op-463c9574-db4a-4a50-9520-70a92c92deff` | `Flow-2026-12-18_11-07-06` |

原始目录均位于 `Tests~/UPilotTest/Logs/UPilot/Flow/Runs`。Camera Canvas、World Space Canvas 和同 Panel 跨文档拖放分别通过独立的 `equipped` 结果断言。编辑器的官方组合菜单、设备文本和组合键均有实际驱动回执。IMGUI 的键鼠选择和字段绑定分别回读了索引 1 和 2。

EditMode `819e94b0-f453-4ee9-becc-cde4c7be6d33` 定向通过 9/9，含覆盖契约、Runner 扫描刷新与重开、通用焦点幂等性和 IMGUI 输入恢复。

## 2026-12-17 · IMGUI-Editor 验收

Unity `6000.3.30f1` 全量 4/4，通过 Operation `op-8f9cac8a-da3e-4e1b-be0a-ebb44157aa48`，原始报告位于 `Logs/UPilot/Flow/Runs/Flow-2026-12-17_23-16-51`。15 种专用 Step 均有成功回读和 Hook 释放回执。下拉菜单经方向键选中第 1 个非默认选项 `Medium`，回读索引为 1，生成结果也包含 `Medium`。按需用例核对双击恰好触发两次、实际滚动、一次显式聚焦、F2 和 Shift+F3。

派生 `editor-imgui` Job 常规 2/2，通过 Operation `op-70d446b1-1c96-4482-8f0b-473fbfe5b2c1`，保留保存测试的 `case0` 和 `case/row`。两轮清理均已验证，无未释放资源。EditMode `27b1e9eb-d1c9-4cfa-aeb0-56ab60b56a7e` 定向 8/8，含实际 Runner 扫描、刷新和重开、教学导入、焦点及覆盖契约。

## 2026-12-17 · Unity 6000.3.30f1 合并验收

| 运行范围 | Operation | 通过 |
| --- | --- | --- |
| 常规 · UGUI 布局及两端运行时主用例 | `op-994f61c3-7e99-45f7-bc2a-7970647f8b17` | 3/3 |
| 常规 · UI Toolkit 编辑器 | `op-3fae5f23-fbc3-4090-a3fc-1ef3d2e3cca7` | 5/5 |
| 全量 · UGUI | `op-3f6431eb-00a5-4254-b191-b6a3380eedb6` | 6/6 |
| 全量 · UI Toolkit 运行时 | `op-815346bc-99a5-4b7d-beca-f9a74db0f42c` | 3/3 |
| 全量 · UI Toolkit 编辑器 | `op-39b6f74d-8518-4046-8f17-dba9d690a54d` | 9/9 |

常规 8 项和全量 18 项分别通过 Flow CI 执行，5 次成功运行都核验了清理、证据和报告。编辑器失败截图行匹配 `FLOW_UI_ASSERTION_FAILED`，Finally 中的附件回读返回 `verified=true`。EditMode `ad087957-82c5-4366-adb7-167d1398cf42` 通过 7 项，含隔离缓存的 Runner 扫描按钮、刷新菜单和重开后的常规及全量清单。

## 运行时页签

[共用页签与 UI Toolkit 工厂](Tests/Fixtures/Runtime/RuntimeUI/RuntimeUiPages.cs)和 [UGUI 工厂](Tests/Fixtures/Runtime/RuntimeUI/UGUI/UguiFlowPages.cs)使用相同的四个页签。每个页签通过 `wait`、`click`、`wait` 确认一次真实切换，同页场景由 `PrepareScenario` 复位并回读场景标识。表中的行对应 StepGroup。UGUI 用层级定位，UI Toolkit 用 UIDocument 加元素名。动作名省略 `upilot.runtime_ui_` 前缀。

| 页签 | 场景 |
| --- | --- |
| `form` | states、click、input、fast-input、focus、values |
| `list` | swipe、wheel、horizontal、position、viewport |
| `gestures` | drag、hold、double |
| `checkout` | checkout |

| 场景 | UGUI | UI Toolkit | 动作与验收依据 |
| --- | --- | --- | --- |
| states | [步骤](Tests/Flow/StepGroups/UGUI/states.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/states.stepgroup.json) | 存在、缺失、可见、启用、禁用和遮挡后的可交互性 |
| click | [步骤](Tests/Flow/StepGroups/UGUI/click.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/click.stepgroup.json) | `click` 保存一次，其他按钮零次 |
| input | [步骤](Tests/Flow/StepGroups/UGUI/input.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/input.stepgroup.json) | 一次 `focus_set` 写入完整字符串，检查焦点、输入值与一次保存 |
| fast-input | [步骤](Tests/Flow/StepGroups/UGUI/fast-input.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/fast-input.stepgroup.json) | 三次 `set` 分别验证整串替换、追加和清空，覆盖中文、特殊字符、长串及无焦点写入 |
| focus | [步骤](Tests/Flow/StepGroups/UGUI/focus.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/focus.stepgroup.json) | 输入中途由夹具转移焦点，检查恢复后的完整文本与一次失焦 |
| values | [步骤](Tests/Flow/StepGroups/UGUI/values.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/values.stepgroup.json) | 布尔与数字断言，UGUI 拖滑块，UI Toolkit 验证整数和延迟提交前后的文本和值 |
| drag | [步骤](Tests/Flow/StepGroups/UGUI/drag.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/drag.stepgroup.json) | `drag` 从物品到槽位，检查装备结果、一次投放和零点击 |
| swipe | [步骤](Tests/Flow/StepGroups/UGUI/swipe.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/swipe.stepgroup.json) | `swipe` 向上滑动，UGUI 先等待列表和起始商品行可命中，再检查停止、位置变化和无误触 |
| wheel | [步骤](Tests/Flow/StepGroups/UGUI/wheel.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/wheel.stepgroup.json) | `scroll` 重复滚轮，检查纵向位置和停止 |
| horizontal | [步骤](Tests/Flow/StepGroups/UGUI/horizontal.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/horizontal.stepgroup.json) | `scroll_to` 回到左端，`swipe` 左滑后检查横向位置 |
| position | [步骤](Tests/Flow/StepGroups/UGUI/position.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/position.stepgroup.json) | `scroll_to` 到归一化中点，检查位置容差和两轴速度 |
| viewport | [步骤](Tests/Flow/StepGroups/UGUI/viewport.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/viewport.stepgroup.json) | `scroll_to` 按项目使用 start、end、nearest、center，检查进入视口、完全可见和商品回读 |
| hold | [步骤](Tests/Flow/StepGroups/UGUI/hold.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/hold.stepgroup.json) | `long_press` 等待目标可交互，按住 1800 ms，核对详情打开、关闭和零点击。UI Toolkit 长按页捕获指针直到释放或取消，拖放页另测位移和投放 |
| double | [步骤](Tests/Flow/StepGroups/UGUI/double.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/double.stepgroup.json) | `double_click` 使用物品，检查 click1、click2 顺序 |
| checkout | [步骤](Tests/Flow/StepGroups/UGUI/checkout.stepgroup.json) | [步骤](Tests/Flow/StepGroups/UIToolkitRuntime/checkout.stepgroup.json) | 组合滚动、选购与装备，独立核对两次业务结果 |

任意一页失败，先看报告中的 Case、StepGroup 和 nodeId。后续未执行的页不能算通过。反例输入 uncommitted 后点击 no-effect，先等待 save=0、other=1 和 saved=original，再由唯一一条即时断言要求已保存，从而验证 RUNTIME_UI_ASSERT_FAILED。释放阶段通过 [UiFixtureSession](Tests/Fixtures/Editor/UIToolkit/UiFixtureSession.cs) 和 [RuntimeUiRelease](Tests/Fixtures/Runtime/RuntimeUI/RuntimeUiRelease.cs) 等待销毁，最后退出 PlayMode。

## 编辑器动作

[主窗口](Tests/Fixtures/Editor/UIToolkit/UPilotEditorAutomationToolkitWindow.cs)每次选页重建内容。[高级控件](Tests/Fixtures/Editor/UIToolkit/UPilotToolkitCoveragePages.cs)包含真实绑定对象、列表、树、工具栏与手势接收区。下表未写前缀的动作属于 `upilot.flow.ui.`。

通用编辑器动作使用窗口类型与验收标题定位。套件通过当前 Flow 夹具凭证设置自有窗口的标题，发现同名窗口时报告歧义，保留其他窗口。

| 选择项 | 分层 | 接收结果 |
| --- | --- | --- |
| `form/default` | 常规 | 元素定位、可用性和折叠；`editor_input` 整串赋值，回读相同文本、一次值变化、零焦点事件和零按键，验证保存次数 |
| `fields/default` | 常规 | 字段与绑定、列表与树、排序、滚动条、页签、下拉、掩码、列宽和分栏 |
| `pointer/default` | 常规 | 悬停、双击、拖动、单次滚轮偏移、编辑器命令和面包屑导航 |
| `cross-window/default` | 常规 | 同一载荷投向两个接收区，接受区记录一次投放及原资产路径，拒绝区记录一次更新和零投放，Finally 验证原窗口和资产释放 |
| `fixture/default` | 常规 | 截图页的显式 FastCapture 和 Flow 界面截图，核对保存文件和原窗口归属 |
| `menus-commands/default` | 按需 | Unity 6.3 官方宿主下的弹出菜单与上下文菜单，验证可选、禁用、回调和官方拖动结束 |
| `official-input/default` | 按需 | 官方指针与滚轮配合虚拟 Input System，F8 只按下和弹起一次，滚轮偏移保持正确 |
| `ensure-focus-toolkit/default` | 按需 | 对同一接收者执行一次 `upilot.flow.ui.focus`，核对通用编辑器按键和滚轮回执 |
| `failure-snapshot/default` | 按需 | 取得原夹具的 Unity 窗口焦点，故意触发断言失败，回读关联原失败的截图文件 |

普通滚轮和表单使用原面板目标。Input System 的单键、文本和组合键按需聚焦对应接收者。套件唯一的显式焦点 Step 在 `ensure-focus-toolkit` 验证 `upilot.flow.ui.focus`。失败截图的专用夹具在获取阶段通过 `Host.Focus` 建立 Unity 窗口焦点。其余拖放边界在[模块契约](Tests/Fixtures/Flow/editor-cross-window-drop-contracts.flow.json)中定向运行。CSV 和 JSON 的冻结与行展开由导入契约测试独立验证。

## 布局与验证边界

[UiLayoutSession](Tests/Fixtures/Editor/UGUILayout/UiLayoutSession.cs) 在临时场景建立三个矩形。重载后先检查 `unity_ugui_catalog` 中的 enabled、busy 和 callableNow，插件未就绪时单独报告。由 `upilot.ugui.resolve_targets` 和 `upilot.method_call` 分别提供有序 ID。每次 `upilot.ugui.preview` 后先用 `upilot.ugui.assert_rect` 核对未写入，再将原计划的 planId 和 token 绑定到 `upilot.ugui.apply`，独立检查对齐、分布、移动和调整大小的结果。`upilot.ugui.capture` 输出 640 × 360 离屏图片，核对资源释放。这里只统计 Flow 内置动作，插件内其他 MCP 命令不自动算作 Flow 覆盖。

[UiSuiteContractTests](Tests/Editor/Integration/UiSuiteContractTests.cs) 对照已编译 Step 和菜单清单检查引用、运行时生命周期与返回类型。[Runner 回归](Tests/Editor/Integration/FlowRunnerWorkspaceTests.cs) 另查冒烟与常规回归的选行。发现和静态校验不能替代真机运行。新动作应同时补入对应页签、业务回读及本清单。

## 点击证据与恢复验收

两个版本均在实际调用 `unity_operation_start` 后、首次查询状态前中断本地 CI 客户端。用同一个 job 和原始回执执行 [CLI 恢复](../../skills/upilot-flow/references/flow-ci-reports.md#continue-an-interrupted-observation)，核对原始回执字节未变、Operation 和 Run 身份一致、原观察期限未变、Start 只发生一次。重新连接时 Editor 未就绪会拒绝观察，待原服务就绪后仍使用原回执。

遮挡反例复用两个运行时套件的 `states` 页和原清理步骤。在检测到 `covered` 不可交互后向原对象发起一次 `upilot.runtime_ui_click`，预期提交阶段拒绝。核对报告中唯一失败动作、`checkpointJson.clickFailure.errorCode` 为 `RUNTIME_UI_NOT_INTERACTABLE`、`stage` 为 `admission`、`latest.reason` 为 `occluded`，且 `receipt.dispatched` 为 false。UGUI 在屏幕坐标命中带实例 ID 的 `shield`，UI Toolkit 在面板坐标命中 `Label#shield`。诊断只记录原调用采集的样本，无法还原早先未记录的命中对象。

| 直接回归 | 6.3 | 2022.3 |
| --- | --- | --- |
| PlayMode NUnit | 4/4，`cc2b9e4b-a8f4-4e46-b5ff-2a7137d0eb4d` | 3/3，`34a769e3-ca14-4957-aef3-030fab7a7189` |
| 遮挡反例与中断恢复 | `op-3bc2f650-6a47-4a88-8adc-a7b5743a04aa` | `op-2af5d145-edbd-47c6-97c8-60f6365bce8a` |
| 完整 runtime-ui | `op-d293cd0f-fdef-4e42-b817-b6a9c7f198d8` | `op-1d932600-db2f-43df-9be0-9531698260d8` |

两端均核对终态、清理、报告与证据。6.3 单独覆盖 TMP。上表不含 Unity 6 首次在清理中退出的运行。目录由两个版本的真实回执和已交付菜单行合并生成，7 个 Unity 6.4 菜单项未执行。

## 文本输入策略验收

`upilot.runtime_ui_input` 与 `upilot.editor_input` 共用下面的参数。用 `mode` 选择替换或追加，用 `strategy` 决定如何写入。清空时传 `"mode": "replace", "text": ""`。完整定位参数见上方各页的 JSON。

| strategy | 写入方式 | 何时使用 |
| --- | --- | --- |
| `focus_set` | 已聚焦时直接写入，否则在写前只申请一次焦点。核实后整串赋值 | 普通表单、保存流程 |
| `set` | 不请求焦点，直接整串赋值 | 数据准备、长文本、中文与特殊字符 |
| `keyboard`（省略时默认） | 逐个提交组件按键事件，沿用原焦点恢复和进度核验 | 按键过滤、打断恢复、延迟字段编辑缓冲区、IMGUI |

两种整串策略使用 UGUI 或 TMP 的 `text`、UI Toolkit 的 `TextField.value`，赋值后检查原控件的文本和值。相同值可能不发通知。延迟字段会直接提交，存在未提交编辑时拒绝快速追加。写前基线变化、回读不符或缺少可写属性时直接失败，不切换策略或重放。焦点预算按 Case 内同一控件累计，保存后再清空可能消耗一次恢复额度。编辑器 `focus_set` 需要系统前台、窗口与控件焦点，运行时只需要控件焦点。整串输入不覆盖系统输入法。

两端共验收 17 行 Flow。每端运行两个主 Case、5 个编辑器 Case 和 1 个 RenderTexture 专项，6.3 另跑 1 个 TMP 专项。原始报告均已核对清理与证据。编辑器的警告来自成功时跳过的 `failure_snapshot`。同一编辑器表单的替换和追加两步合计耗时如下，按报告中两步的起止时间相减再求和，仅供单次对照。

| 工程 | 旧版逐键 | 本轮 focus_set |
| --- | ---: | ---: |
| Unity 6.3 | 7856 ms | 1912 ms |
| Unity 2022.3 | 9742 ms | 1956 ms |

| 本轮来源 | 6.3 | 2022.3 |
| --- | --- | --- |
| runtime-ui | `op-880a443f-d044-437b-afb6-67d417c48631` | `op-5a2afb42-5cb2-4133-beb4-53c3b25a7f1e` |
| editor-toolkit | `op-bfbf0ce5-c05d-443d-a9fb-9e0bb45fd08b` | `op-77f90797-ec51-44a7-9f73-49a7cb42b5f1` |
| UGUI-TMP | `op-3b7f9c4e-b2d5-428d-ab8b-56c6b9937c6d` | 缺适配器 |
| UIToolkit-Texture | `op-f1712823-5c04-4e72-bdb9-3f53adc5ef3e` | `op-729df63f-3bd4-4f87-b2bd-6a9a57463ea3` |
| NUnit 各 8 项通过 | `1854af99-7c43-449c-945e-0cb4b42a4f6d` | `0b803dd0-157d-46da-83f9-5f9856d08379` |

NUnit 验证默认值、策略与模式组合、非法参数、只读、禁用、基线改变、焦点额度耗尽和回调改写。运行时整串输入检查点的 plannedInputEvents 和 appliedInputEvents 均为零。编辑器用事件计数器验证一次聚焦、四次值变化与零按键。6.3 首次运行的 CI 观察中断，最终验收使用保留原始回执的同一操作恢复观察。另一次复跑在 UGUI 长按后显示详情时发现关闭按钮暂时不可交互。现在通过 close-ready 单独等待原按钮可交互后再点击。2022.3 编辑器一次复跑检测到桌面按键占用，运行时一次切页在等待可交互之后仍被拒绝。以上中断与失败均保留原记录，未计入上表。

## 套件整理阶段验收记录（输入策略修改之前）

本轮逐项核对两个工程的 JUnit、caseResult 与 Operation。6.3 通过 20 行，2022.3 通过 15 行，含每端 4 行预期失败。跨工程去重后的 13 个套件有通过记录。正常验收记录中 67 种 UI Step 返回 Succeeded，另有 failure_snapshot 在故障路径执行成功。失败路径可查 6.3 的 op-63b6c525-aed2-4ee0-a73d-9778f2602f09，该次故障不计入通过行数。菜单专项没有可用的 6.4 宿主。下列运行编号可在各工程 Logs/UPilot/Flow/Runs 中关联原始报告，CI 复跑不计入独立行数。

| 来源 | 6.3 Operation | 2022.3 Operation |
| --- | --- | --- |
| UGUI-Layout | `op-436937f7-5b44-4f2b-8b5b-b7d5e5a2f8a7` | `op-0abcbf8b-378e-4cf2-9222-6024d08530da` |
| UGUI-LayoutNegative | `op-42cf5f3f-a853-48c8-97d8-abbe365c8e6d` | `op-78616379-c295-498c-940a-74b6f9ad1182` |
| UGUI-Negative | `op-4fdcd206-2df3-4e44-bc4c-71769da355f9` | `op-365747ef-db4a-43fc-b67e-a287c9d737f1` |
| UGUI-Runtime | `op-f7433428-ca5c-474e-9c9f-9fa8011a1a7a` | `op-114beb53-827b-4bbc-821b-58ff5d1f3e7f` |
| UGUI-Runtime + UIToolkit-Runtime | `op-b8f3ffe7-a847-48b7-baa7-02c140a80f0a` | `op-7d1286ed-4d03-4b8d-a201-1b1a89f7ae4f` |
| UGUI-TMP | `op-ed60daf6-229c-4e26-a698-c8c4892f49f2` | — |
| UIToolkit-Advanced | `op-b97ec41e-e261-4d1f-8add-4c9bffcca1dd` | — |
| UIToolkit-CrossWindow | `op-11c12007-71c9-4f2b-a756-c589fe8c4187` | `op-5a6cbae5-8cc4-4e16-8217-b980ce801618` |
| UIToolkit-Editor | `op-52fe2cda-e633-4068-b3a1-003987e1c13d` | `op-5b98fc32-c2be-46a5-8c4a-2bbd0d224485` |
| UIToolkit-InputSystem | `op-07430d95-e7fc-45e9-85fa-1c0b8b0d5efc` | — |
| UIToolkit-Negative | `op-a492be04-57b4-455f-822d-139e71d48020` | `op-7eff1ed6-ab1e-4fd3-ad6f-c3324f8ab9bb` |
| UIToolkit-Runtime | `op-e132deec-0604-408d-b6bc-9476620963ac` | `op-f9fa17ad-bec5-4da9-846d-3c8cf486f6d5` |
| UIToolkit-Texture | `op-97048ba3-e0c0-42d2-ac15-15501b2fca95` | `op-2418f489-201a-445a-bc1e-1e565b29c217` |
| UIToolkit-Versioned | — | `op-775440dd-257e-4e30-a124-2e193b7a6b6a` |
| editor-toolkit | `op-50f588d0-dbd2-4939-bca8-6be3e44bf4ba` | `op-ad781d0e-c777-4d4a-ad5f-d9a2825653c4` |

两端定向 NUnit 各 5 项全部通过，测试结果为 authoritative，清理已验证。6.3 的 runGuid 为 `d09a94a6-12a1-48ed-aea4-548e07df733d`，2022.3 为 `4d44a3a2-25f8-45dc-99e1-90d41294bfae`。另用 operation_validate 核对空路径列表、重复路径、未声明输出、无类型的 /value 和类型不匹配，5 项均在启动前被拒绝。

复跑时发现 UGUI 射线未命中、输入框暂不可交互，以及 UI Toolkit 长按已派发却未打开详情。现先检查命中条件，并将两个长按页的保持时间设为 1800 ms。长按页还将捕获与拖动取消逻辑分离。编辑器 CI 曾在聚焦时检测到桌面仍有按键按下，按原规则停止。最终两份派生 Job 已在两个工程串行通过，均返回 exitCode 0。执行时请留出独占桌面，先查失败节点再判断是否为业务失败。
