"""UGUI Layout: explicit preview/apply tools and bounded document/capture operations."""
from typing import Literal
from pydantic import Field
from .editor_plugin_common import PluginModel, EmptyRequest, StartIdentity, plugin_tool

class Color(PluginModel):
    r: float = 1
    g: float = 1
    b: float = 1
    a: float = 1

class LayoutParameters(PluginModel):
    axis: Literal["x", "y", "both"] = "x"
    edge: str = "min"
    reference: str = "selectionBounds"
    referenceId: str = ""
    space: str = "parent"
    spaceId: str = ""
    mode: str = "centers"
    nestedSelectionPolicy: str = "reject"
    direction: str = "first"
    widget: str = "empty"
    component: str = "image"
    name: str = ""
    assetPath: str = ""
    assetGuid: str = ""
    localFileId: str = ""
    documentId: str = ""
    referenceImageId: str = ""
    outputPath: str = ""
    text: str = "Text"
    saveMode: str = "prefab"
    unsavedPolicy: str = "cancel"
    resizeAnchor: Literal["pivot", "min", "center", "max"] = "pivot"
    persistencePolicy: Literal["respectStage", "editOnly"] = "respectStage"
    gap: float = 0
    width: float = 100
    height: float = 100
    x: float = 0
    y: float = 0
    opacity: float = 0.5
    rotation: float = 0
    spacing: float = 0
    allowOverlap: bool = False
    allowReorder: bool = False
    overwrite: bool = False
    nativeSize: bool = False
    active: bool = True
    recursive: bool = False
    locked: bool = False
    visible: bool = True
    includeScrollbars: bool = False
    columns: int = Field(default=5, ge=1, le=1000)
    pageSize: int = Field(default=100, ge=1, le=500)
    offset: int = Field(default=0, ge=0)
    pixelWidth: int = Field(default=1024, ge=16, le=4096)
    pixelHeight: int = Field(default=1024, ge=16, le=4096)
    order: list[str] = Field(default_factory=list, max_length=1000)
    color: Color = Field(default_factory=Color)
    raycastTarget: bool = False

class LayoutRead(PluginModel):
    schemaVersion: int = Field(default=1, ge=1, le=1)
    requestId: str = ""
    operation: str = ""
    targets: list[str] = Field(default_factory=list, max_length=200)
    parameters: LayoutParameters = Field(default_factory=LayoutParameters)

class LayoutStart(LayoutRead):
    requestId: str = Field(min_length=1, max_length=128)
    expectedServerLifecycleId: str = Field(min_length=1, max_length=128)

class LayoutApply(StartIdentity):
    planId: str = Field(min_length=1, max_length=128)
    token: str = Field(min_length=1, max_length=256)

F = "ugui-layout"
unity_ugui_catalog = plugin_tool("unity_ugui_catalog", "ugui.layout.catalog", EmptyRequest, F, "只读UGUI插件状态与操作目录；不启用插件。")
unity_ugui_inspect = plugin_tool("unity_ugui_inspect", "ugui.layout.inspect", LayoutRead, F, "按明确对象身份检查RectTransform和驱动来源，不读取隐式GUI选择。")
unity_ugui_preview = plugin_tool("unity_ugui_preview", "ugui.layout.preview", LayoutStart, F, "冻结UGUI布局/层级/创建操作预览，返回planId/token/changes/warnings；编辑或上下文变化使预览过期。", starts_work=True, mode="edit", idempotent=False)
unity_ugui_apply = plugin_tool("unity_ugui_apply", "ugui.layout.apply", LayoutApply, F, "应用已检查的精确UGUI预览；必须携带原planId/token和Server寿命。同ID不重放，一次Undo仅覆盖适用的单批对象编辑。", starts_work=True, writes=True, mode="edit", idempotent=False)
unity_ugui_status = plugin_tool("unity_ugui_status", "ugui.layout.status", LayoutRead, F, "观察原UGUI requestId，区分编辑、保存、回滚和资源释放。")
unity_ugui_document_query = plugin_tool("unity_ugui_document_query", "ugui.document.query", LayoutRead, F, "分页查询明确目录下Prefab文档，不打开/保存/导入它们。")
unity_ugui_document_preview = plugin_tool("unity_ugui_document_preview", "ugui.document.preview", LayoutStart, F, "预览document.*操作，冻结Prefab/Variant和文件基线。保存资产与Unity Undo分别处理。", starts_work=True, mode="edit", idempotent=False)
unity_ugui_document_apply = plugin_tool("unity_ugui_document_apply", "ugui.document.apply", LayoutApply, F, "应用已检查的文档预览；遵守原文件基线、备份和保存读回。", starts_work=True, writes=True, mode="edit", idempotent=False)
unity_ugui_reference_query = plugin_tool("unity_ugui_reference_query", "ugui.reference.query", LayoutRead, F, "只读指定documentId的参考图记录。")
unity_ugui_reference_preview = plugin_tool("unity_ugui_reference_preview", "ugui.reference.preview", LayoutStart, F, "预览reference.add/update/remove/import；文件与内容哈希属于冻结预览。import创建实际Sprite/Image，需明确目标路径。", starts_work=True, mode="edit", idempotent=False)
unity_ugui_reference_apply = plugin_tool("unity_ugui_reference_apply", "ugui.reference.apply", LayoutApply, F, "应用已检查参考图预览并回读持久化结果。", starts_work=True, writes=True, mode="edit", idempotent=False)
unity_ugui_runtime_baseline = plugin_tool("unity_ugui_runtime_baseline", "ugui.runtime_patch.baseline", LayoutStart, F, "在EditMode显式记录一个UI根的PlayMode修改带回基线；不进入PlayMode。", starts_work=True, writes=True, mode="edit", idempotent=False)
unity_ugui_runtime_capture = plugin_tool("unity_ugui_runtime_capture", "ugui.runtime_patch.capture", LayoutStart, F, "在PlayMode显式采集原基线UI的受支持修改；退出播放不会自动写回，需runtime.apply预览和应用。", starts_work=True, writes=True, mode="play", idempotent=False)
unity_ugui_runtime_status = plugin_tool("unity_ugui_runtime_status", "ugui.runtime_patch.status", LayoutRead, F, "只读PlayMode补丁与原基线，不自动回写。")
unity_ugui_capture_start = plugin_tool("unity_ugui_capture_start", "ugui.capture.start", LayoutStart, F, "为明确UI根启动有界PNG捕获；固定requestId，使用现有捕获owner，不能覆盖不属于本次的资源。", starts_work=True, writes=True, mode="edit", idempotent=False)
unity_ugui_capture_status = plugin_tool("unity_ugui_capture_status", "ugui.capture.status", LayoutRead, F, "观察原PNG捕获requestId、输出及清理，不重复启动。")
unity_ugui_capture_cancel = plugin_tool("unity_ugui_capture_cancel", "ugui.capture.cancel", LayoutStart, F, "请求取消原PNG捕获并继续观察释放结果；插件忙或已禁用仍可观察和取消原工作。", writes=True)
