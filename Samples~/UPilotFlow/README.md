# UPilot Flow UI 基础示例

两个编辑器宿主分别验证 UI Toolkit 和 IMGUI。UI Toolkit 宿主按「表单与字段」「集合与布局」「菜单与输入」切换。IMGUI 的两个页签是「基础控件」和「保存与焦点」。

| 技术 | 简洁 YAML | 测试内容 |
| --- | --- | --- |
| UI Toolkit | `editor-toolkit-basics.flow.yaml` | 表单、选择器和属性、条件与有界循环、字段、列表与树、分栏、滚动及编辑器命令 |
| UI Toolkit | `02-data-driven-csv.flow.yaml` | 从 `users.csv` 冻结两行输入，每行重置表单后断言 |
| UI Toolkit | `05-custom-action-and-json.flow.yaml` | 从 `users.json` 冻结两行输入，演示注册的自定义动作 |
| UI Toolkit | `35-menu-advanced.flow.yaml` | 真实弹出菜单、上下文菜单、可用和禁用项。使用官方 UI Test Framework 6.4 宿主 |
| IMGUI | `99-imgui-example.flow.yaml` | 原生选择器、输入、按钮及状态回读 |

## 操作目标高亮

在 **UPilot → 高级设置 → Flow → 日志与调试** 调整「显示操作目标」和停留时间。默认开启，首次绘出之后停留 300 毫秒，可设置为 0–5000 毫秒。设为 0 时仍请求绘制一帧。输入与点击前会显示本次实际目标，观察步骤取样时展示一次。跨窗口拖放同时标出两端。无界面、离屏或关闭展示时直接执行。展示沿用当前 Step 的期限，剩余预算不足时跳过预览，等待首帧最多 500 毫秒。

编辑器 UI Toolkit 与 IMGUI 可在对应 Step 支持的模式下使用。PlayMode 的游戏界面需要可见的 Game View，支持屏幕 UIDocument 和 Display 0 的 uGUI／TMP。自定义编辑器 IMGUI 可传入宿主窗口和实际控件矩形。

其他 Editor 工具可在自己的 Editor-only asmdef 引用 `UPilot.TargetHighlight.Editor`，引入 `CodingRiver.UPilot.Highlighting`。以下调用都在 Unity 主线程执行。

| API | 参数或结果 |
| --- | --- |
| `HighlightTarget.EditorElement(host, element, label)` | 实际 EditorWindow 与属于它的 VisualElement |
| `HighlightTarget.WindowRect(host, rect, label)` | 窗口内容区左上角为原点的 GUI 点。可传 `Func<Rect?>` 读取当前可见矩形，目标失效时返回 null |
| `HighlightTarget.RuntimeElement(document, element, label)` | PlayMode 下已绑定的 UIDocument 和元素 |
| `HighlightTarget.CanvasControl(rectTransform, label)` | uGUI/TMP 实际控件的 RectTransform，沿用 Display 0 与所属 Canvas 相机 |
| `TargetHighlighter.Show(params HighlightTarget[] targets)` | 立即返回此次展示的 HighlightHandle。同组多个目标并行绘制 |
| `TargetHighlighter.IsEnabled`, `HoldMilliseconds` | 项目设置的只读值 |
| `handle.Status`, `IsFinished`, `PaintedTargetCount`, `SkipReason` | 绘制状态、终态、实际绘制目标数及跳过原因 |
| `handle.Dispose()` | 提前撤除本句柄拥有的标记，可重复调用 |

在已有 Editor 协程中可以这样展示拖放两端：

```csharp
using var preview = TargetHighlighter.Show(
    HighlightTarget.EditorElement(sourceWindow, sourceItem, "拖拽源"),
    HighlightTarget.EditorElement(targetWindow, dropArea, "放置目标"));
while (!preview.IsFinished)
    yield return null;
```

结束状态包括 Completed、Skipped 和 Cancelled。Completed 表示至少一个目标绘出并结束展示，实际数量由 PaintedTargetCount 给出。Skipped 的原因可为 Disabled、Headless、NoDrawableTarget 或 PaintTimeout。业务效果由调用方自己的事件回执与断言验证。单独的 C# 调用不依赖运行中的 Flow 或 MCP 连接。

示例文件位于 `Yaml/`。每个文档使用 `schemaVersion: 2`，并通过 FlowYamlClient、Flow Runner 的简洁 YAML 导入或 `unity_flow_yaml_import` 的 `upilot.flow.yaml-import/4` 合同编译为原生计划。CSV、JSON 各用独立文档以保留真实外部数据源和每行结果。原生菜单示例在相应 Provider 可用时从真实 EditMode UnityTest continuation 执行。
