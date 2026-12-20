# 运行时 UI 输入和定位

从 [Step 声明](../../../../Editor/Flow/Steps/BuiltIn/RuntimeUiGestureSteps.cs) 追到 Editor/Core 的 RuntimeUiGesture、RuntimeUiToolkitPointer 和 Editor/Optional/RuntimeUI.UGUI 适配器。公开参数示例见[运行时 UI](../../../../skills/upilot-flow/references/flow-runtime-ui.md)。区分实际 Player 帧和 Editor 更新。

## Flow 文本输入策略

`upilot.runtime_ui_input` 和 `upilot.editor_input` 的 `strategy` 与 `mode=replace|append` 正交。省略或选 `keyboard` 保留原逐事件、焦点恢复、编辑缓冲区与验证语义。`set` 不请求焦点，`focus_set` 只在写前按原层级获取一次并核实，失败不重新获取。快速路径在原授权阶段检查绑定、可交互性、可写性和冻结的输入基线，按完整结果调用一次普通通知属性，再读回原对象文本与值。变化、截断或重写不可重试。运行时支持 uGUI、TMP 的 text 及 UI Toolkit TextField.value，编辑器只支持 UI Toolkit TextField.value。延迟字段的属性赋值会提交值，待提交缓冲区测试用 keyboard。IMGUI 不支持属性写入。保留独立 selector Step 和 MCP 输入命令的原有契约。

uGUI 和 TMP 的 `focus_set` 需区分 EventSystem 选中、输入框激活和 Canvas 可交互这三个状态。原输入框仍被选中、可写且基线未变时，原生激活尚未完成、中心仍在根画布内但回调屏幕范围错配或渲染器剔除可在原 Step 期限内只读等待。规划阶段和提交写入前都检查，等待时记录 `awaitingInputFrame`、实际观察和原因。禁止重新点击或换绑。禁用、透明、遮罩裁剪、可见但射线未命中等情况仍拒绝写入。进入 setter 后不得再次派发。

## 点击被拒的现场证据

`runtime_ui_click` 只记录原调用实际使用的射线或面板命中，保存准入样本、最近检查阶段、坐标空间、命中与目标身份、拒绝码。无命中、未检测、遮挡、裁剪和不可用需可区分。名称限长，不复制控件文本与输入值。沿用原异常、回调授权和检查点写入边界，不额外派发、重选或重试。验证应包含 uGUI、TMP 及 UI Toolkit 的真实遮挡和派发期间命中变化。

Display 0 的 Overlay 对断言、点击、输入和手势统一使用根 Canvas.pixelRect 判定几何范围。Screen 尺寸只作为独立观测，其他模式保留原相机和屏幕检查。即时断言只读一次。PlayMode 下遇到 GUI 事件或 GameView 尺寸错配时，存储唤醒由已注册的常规 Editor 更新继续推进。观察检查点保留帧、上下文、尺寸、裁剪和真实命中原因，禁止从诊断快照恢复输入授权。

普通 set 可在首次冻结和提交前识别同一 Overlay 的暂时无命中，条件与点击一致。仅在未调用 setter、原绑定及基线有效时等待后续帧，继续原派发阶段，不请求焦点。focus_set 和 keyboard 保持各自的焦点预算和已派发事件进度。正常无命中和真实遮挡立即失败。

UGUI 与 TMP 的 Overlay 点击在指针按下前核对原 Canvas。仅在中心仍落在根 Canvas 内、控件启用且未被裁剪、射线无命中，同时屏幕范围与画布不一致或渲染器剔除时，允许按原 Step 时限等待后续 Player 帧。检查点保留 `deferredAdmission`，记录准入时的点、帧、屏幕尺寸、画布尺寸和剔除标记。等待不发指针事件，恢复后仍须在提交阶段核验原身份和真实命中。控件离开画布、禁用、透明、遮挡或正常可见却没有命中，仍按原规则拒绝。开始派发后不能重新点击。

## uGUI
适用于稳定、未暂停的 PlayMode 和 Display 0。六个动作使用原 Flow 执行器、原有普通场景对象选择器和可选 uGUI 程序集。覆盖标准控件和自定义事件处理器，采用 EventSystem 单指针。直接读取物理设备状态、多指、录制路径、虚拟列表未创建子项和 DontDestroyOnLoad 选择器不在本期。

### 接口和坐标

以下 ID 均有 `upilot.runtime_ui_` 前缀。动作要求 backend=ugui、target 精确对象、最新 Editor 事实、写权限、runtimeUiInput，支持 JSON/YAML/C#。无需系统前台和键盘焦点。单指针以左键模拟，按压前确认有效 Canvas、射线、处理器及可交互性，非 Overlay 要求活动 worldCamera。点为 {x,y}，左下为 (0,0)，右上为 (1,1)，默认中心。ScrollRect 使用 viewport（缺省用自身），其余使用 RectTransform。各点转换成屏幕坐标并冻结，移动时只更新真实命中。不得换绑原对象或自动操作其他列表。

|阶段|动作|契约|
|---|---|---|
|P0|drag|start 默认中心，end 为目标内终点。有 endTarget 时 end 相对该对象且默认中心，验证实际 IDropHandler。durationMs=500，steps=10。|
|P0|swipe|direction 为 up/down/left/right，指针沿指定方向以中心对称移动 distance 个边长（默认 0.6，介于 0 与 1 之间），durationMs=300，steps=8。复用 drag。|
|P0|scroll|point 默认为中心，deltaX/deltaY 为原生滚轮增量，默认 0，不能同时为零。repeat=1，intervalMs=100，每次重新核对 IScrollHandler。|
|P1|long_press|保持 durationMs=1000 后释放。dispatchClick 默认 false。期间只按下一次，弹窗遮挡时仍可释放有效原对象。|
|P1|double_click|intervalMs=150，两次完整点击，clickCount 为 1、2，第二次按下前复核身份、遮挡和实际间隔（小于 300ms）。失败不补点。|
|P1|scroll_to|mode=normalized 指定 horizontal 或 vertical 或两者，范围 [0,1]，左/下为 0。mode=item 要求已实例化的 Content 后代 itemTarget，可选 alignment=nearest（默认）、start、center、end。|

移动时长为正，采样数至少两个，easing 支持 linear（默认）、easeIn、easeOut。按单调时钟及真实 Player 帧推进，每帧至多一个采样，采样进度不得提前，报告计划和实际差异。普通拖动或滑动不投放。指针记录 press/current Raycast、pressPosition、position、delta、pointerPress、rawPointerPress、pointerDrag、dragging 与进入退出路径。按 Unity 的 Down、InitializePotentialDrag、阈值判断、BeginDrag、Drag、Up、显式 Drop、EndDrag 顺序执行。初始化后尊重 useDragThreshold；按压对象和拖动对象不同时，开始拖动后释放原按压，禁止误点子按钮。BeginDrag 后必须仍有有效移动。拖动期间允许离开起始控件。拖动和滑动不直接修改滚动属性和惯性。

### 观察与定位

扩展 wait/assert。horizontalNormalizedPosition、verticalNormalizedPosition、scrollVelocityX、scrollVelocityY 使用原数值比较器；scrollSettled 要求三个不同 Player 帧的样本，内容位置相邻变化不超过 0.5 个视口本地单位且速度不超过 1 单位/秒。assert 对此条件采集一个三帧窗口，wait 持续观察至原时限。inViewport、fullyInViewport 以 target 为子项、scrollTarget 为容器，按视口局部几何交集或完整包含判断。射线可交互性单独断言。

scroll_to 是准备现场的 semanticPositioning。冻结 ScrollRect、Content、Viewport 和子项，基于局部几何计算启用轴的位置，start 对齐左/上，end 对齐右/下，nearest 保持已完整可见项或采用最小位移。限制到可达范围，停止惯性并一次设置，跨帧回读，不补写。归一化位置容差 0.001，子项对齐容差 1 个本地单位，超过视口的子项验证可达对齐及交集。未创建或非所属子项失败。

### 执行和故障处理

在 RuntimeUiAutomationService 的现有适配器上新增可选手势和滚动能力。Flow Core 不依赖 uGUI。保留手势 Step、计划、会话、轨迹和回执。静态验证无场景副作用，复用执行器准备的参数、唯一 Ticket、提交阶段和原期限，Execute 一次，Poll 只读。无独立 Update 或后台执行器。每个副作用前校验授权、原身份和时限，阶段提交前禁止输入。Domain Reload 不恢复手势，未知结果不重放。报告实际事件、对象、时间、采样间隔、滚动前后值、释放回执，businessEffectVerified=false，业务效果由独立断言证明。

中断后仅在原执行器 Cleanup 授权及原对象有效时，分别最多派发一次尚未释放的 PointerUp、EndDrag，不发 Click、Drop、移动。派发前消费资格。不变更执行器 Finally 失败策略。未知或失效如实报告，不重放，不回滚业务，业务恢复由 Case Finally 负责。异常保留原始栈并进入红色日志。错误区分缺失处理器、拖动阈值、错误投放、滚动路由、双击窗口、定位不符、失效、遮挡及未确认释放。

## UI Toolkit

扩展原有 upilot.runtime_ui_* 六个动作和 wait/assert 的七个条件。backend=uitoolkit。PlayMode 使用运行时 UIDocument、VisualElement、标准 ScrollView 及命名子项，支持屏幕及 RenderTexture Panel。保留 uGUI、TMP 契约。暂不覆盖虚拟化列表、跨 Panel 拖放、EditorWindow、物理设备、多指、脚本域重载。不修改全局编译偏好或执行器核心。

### 绑定及执行

- target 仍是文档 GameObject 选择器。六个动作和七个新条件必须给 elementName，文档内名称精确唯一。drag 可用 endElementName，endTarget 仅在指定终点名称时可用，默认同文档。scroll_to 的 itemElementName 在已绑定 contentContainer 内唯一。视口观察 elementName 指子项，scrollElementName 指父列表，scrollTarget 默认同文档。跨文档操作限同一 Panel。禁止跨后端混用参数。
- 复用 RuntimeUiBinding，冻结原文档、元素、Panel、视口和内容，禁止失效后换绑。保留 uGUI 公开服务接口，增加绑定感知的能力分发。沿用现有已提交阶段、单次执行、原截止时间、取消和清理授权。每个副作用前核对授权和身份，每个 Player 帧至多一个移动样本。回执记录 backend、元素、指针、捕获、取消、计划和实测时长、移动次数、滚动前后、速度来源和释放状态。派发不能证明业务效果。
- 归一化点以左下为原点，默认中心，在元素局部矩形或 contentViewport 内转换到 Panel 坐标。开始冻结轨迹，派发使用真实拾取、传播和捕获。拒绝原有捕获，限定本次合法捕获转移，仅在原授权和原对象有效时至多取消一次并释放自有捕获。失败记录未确认释放，不补发业务 Up、Click、Drop，不重放。异常使用现有诊断通道。

### 拖动、滑动、滚动和观察

- drag 为鼠标左键 Down、Move、Up，默认 500ms、10 步。跨元素释放时用 Panel.Pick 核实终点，业务自行确认投放。swipe 用同一主触摸点 Began、Moved、Ended，默认 300ms、8 步、distance=0.6，方向指手指移动。沿用 linear、easeIn、easeOut。保留 ScrollView 原生惯性和回弹。scroll 发送 WheelEvent，参数和方向沿用 uGUI，转换 Y 轴，重复前重验命中，禁止错投嵌套列表。
- horizontalNormalizedPosition、verticalNormalizedPosition 依据 Scroller 范围计算，左/下 0、右/上 1，无范围为水平 0、垂直 1。scrollVelocityX/Y 根据不同 Player 帧的内容原点位移和单调时间估算，向右、向上为正，单位为布局单位/秒。每次 Step 独立采样，至少两帧。scrollSettled 三帧两个区间，位置变化各不超过 0.5、速度大小各不超过 1。assert 取一个完整窗口，wait 使用原期限。inViewport 和 fullyInViewport 用子项四角转至视口局部坐标判断有效交集和完整包含，交互性另验。

### 复合操作和定位

- long_press 鼠标按住默认 1000ms，默认发 PointerCancel 并释放自有捕获，允许弹窗出现。仅 dispatchClick=true 复验命中后正常抬起。double_click 两轮原生点击，默认间隔 150ms，实际按下间隔小于 300ms，复验目标，验证 ClickEvent 计数 1、2，不补发。
- scroll_to 先等布局有效及滚动稳定，一次设置 scrollOffset，跨帧回读，禁止重复写。normalized 指定一个或两个轴，未指定轴不变。item 对齐 nearest、start、center、end，限制到可达范围，超大子项要求可达对齐及交集。误差分别不超过 0.001 和 1 个局部单位，禁用轴、错误子项、虚拟化列表明确失败。定位不计作滚动输入。

## 定向回归

RuntimeUiGestureContractTests 和 RuntimeUiToolkitGestureContractTests 覆盖纯校验、能力和参数互斥。取消回归可选 RuntimeUiToolkitGestureTests.InterruptedDragCancelsOnce 与 CancelReturnsToOriginalElementWithoutCapture。PlayMode 检查三种 Canvas、缩放和离屏 Panel、遮挡和失效、滚轮嵌套、捕获转移、取消和超时。用共享包 Core 下 ugui-gestures.flow.json 和 uitoolkit-gestures.flow.json 核对商城定位点击、背包一次投放、长按零误点和两次原生点击，逐项核对释放和 Finally。域重载中断与终态分类见[执行器待办](../../../../TODO_UPilot.mcd)。
