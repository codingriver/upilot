"""Read-only rendering facts plus explicitly owned overlays and isolated samples."""
from typing import Literal
from pydantic import Field, model_validator
from .editor_plugin_common import PluginModel, EmptyRequest, RequestIdentity, StartIdentity, plugin_tool

class RenderingScan(StartIdentity):
    scope: Literal["SelectedRoot", "CurrentScene", "LoadedScenes", "AssetFolder"] = "CurrentScene"
    folder: str = "Assets"
    rootGlobalObjectId: str = ""
    rootWireId: str = ""
    cameraGlobalObjectId: str = ""
    cameraWireId: str = ""
    domainId: str = ""
    timeoutSeconds: int = Field(default=120, ge=30, le=600)
    maxCandidates: int = Field(default=10000, ge=1, le=10000)
    maxFindings: int = Field(default=50000, ge=1, le=50000)
    includeInactive: bool = True
    includeDisabled: bool = True

class RenderingQuery(RequestIdentity):
    objectKey: str = ""
    text: str = Field(default="", max_length=512)
    kind: Literal["findings", "renderers", "meshes"] = "findings"
    offset: int = Field(default=0, ge=0)
    limit: int = Field(default=100, ge=1, le=500)
    expectedSnapshotId: str = ""
    queryKey: str = ""
    @model_validator(mode="after")
    def bind_page(self):
        if self.offset > 0 and (not self.expectedSnapshotId or not self.queryKey):
            raise ValueError("Later pages must retain expectedSnapshotId and queryKey from the original query.")
        return self

class RenderingOverlay(StartIdentity):
    scanId: str = Field(min_length=1, max_length=128)
    windowWireId: str = Field(min_length=1, max_length=128)
    domainId: str = Field(min_length=1, max_length=128)
    objectKey: str = ""
    timeoutSeconds: int = Field(default=60, ge=5, le=300)

class RenderingExport(StartIdentity):
    scanId: str = Field(min_length=1, max_length=128)

class RenderingEvidence(StartIdentity):
    scanId: str = Field(min_length=1, max_length=128)
    sampleId: str = Field(min_length=1, max_length=128)

class RenderingSample(StartIdentity):
    mode: Literal["baseline", "static", "instancing"] = "instancing"
    geometry: Literal["triangle", "quad"] = "triangle"
    instanceCount: int = Field(default=100, ge=1, le=5000)
    warmupFrames: int = Field(default=60, ge=1, le=3600)
    sampleFrames: int = Field(default=300, ge=1, le=3600)
    rounds: int = Field(default=3, ge=1, le=10)
    timeoutSeconds: int = Field(default=120, ge=30, le=600)
    markerNames: list[str] = Field(default_factory=list, max_length=64)

F = "rendering-diagnostics"
unity_rendering_capabilities = plugin_tool("unity_rendering_capabilities", "rendering.capabilities", EmptyRequest, F, "只读渲染诊断可用性、管线Provider和限制；与AssetProbe独立启用。")
unity_rendering_scan = plugin_tool("unity_rendering_scan", "rendering.scan", RenderingScan, F, "启动只读Mesh/Renderer/合批候选/视锥扫描，固定requestId/期限。事实、推断与测量分开；几何相交不是实际可见或遮挡证明。", starts_work=True, idempotent=False)
unity_rendering_status = plugin_tool("unity_rendering_status", "rendering.status", RequestIdentity, F, "观察原渲染扫描、覆盖范围和清理；不重扫。")
unity_rendering_results = plugin_tool("unity_rendering_results", "rendering.results", RenderingQuery, F, "读取冻结渲染结果；后续页保留expectedSnapshotId/queryKey和同样筛选。缺数据不能当0。")
unity_rendering_details = plugin_tool("unity_rendering_details", "rendering.details", RenderingQuery, F, "读取冻结结果中明确objectKey的诊断事实和规则依据。")
unity_rendering_cancel = plugin_tool("unity_rendering_cancel", "rendering.cancel", RequestIdentity, F, "请求取消原渲染扫描，继续观察同ID清理。")
unity_rendering_overlay_start = plugin_tool("unity_rendering_overlay_start", "rendering.overlay.start", RenderingOverlay, F, "在明确SceneView窗口显示原扫描Bounds/视锥Overlay；固定期限，不修改Renderer.enabled。", starts_work=True, idempotent=False)
unity_rendering_overlay_status = plugin_tool("unity_rendering_overlay_status", "rendering.overlay.status", RequestIdentity, F, "观察原Overlay身份和资源释放。")
unity_rendering_overlay_stop = plugin_tool("unity_rendering_overlay_stop", "rendering.overlay.stop", RequestIdentity, F, "释放精确原Overlay，不停止其它窗口或任务的资源。")
unity_rendering_export = plugin_tool("unity_rendering_export", "rendering.export", RenderingExport, F, "导出原冻结扫描到UPilot受管报告；原子发布和回读，完成后登记保留。", starts_work=True, idempotent=False)
unity_rendering_export_status = plugin_tool("unity_rendering_export_status", "rendering.export.status", RequestIdentity, F, "观察原导出requestId和报告哈希，不重新导出。")
unity_rendering_evidence_associate = plugin_tool("unity_rendering_evidence_associate", "rendering.evidence.associate", RenderingEvidence, F,
    "把本插件已完成且清理和报告已验证的原样例capture关联到指定冻结扫描；导出分列独立测量，不能当成该扫描对象的GPU耗时。", starts_work=True, idempotent=False)
unity_rendering_sample_start = plugin_tool("unity_rendering_sample_start", "rendering.sample.start", RenderingSample, F, "在显式PlayMode运行自有隔离样例：baseline/static/instancing与三角/四边形。复用Profiler owner；不改用户Root，不隐式切模式。", starts_work=True, writes=True, mode="play", idempotent=False)
unity_rendering_sample_status = plugin_tool("unity_rendering_sample_status", "rendering.sample.status", RequestIdentity, F, "观察原隔离样例、各轮captureId、报告与资源释放；未验证marker不计为0。")
unity_rendering_sample_cancel = plugin_tool("unity_rendering_sample_cancel", "rendering.sample.cancel", RequestIdentity, F, "取消精确原隔离样例并释放它拥有的资源，不停止其它capture。", writes=True)

class RenderingCompare(PluginModel):
    schemaVersion: int = Field(default=1, ge=1, le=1)
    firstRequestId: str = Field(min_length=1, max_length=128)
    secondRequestId: str = Field(min_length=1, max_length=128)

unity_rendering_sample_compare = plugin_tool("unity_rendering_sample_compare", "rendering.sample.compare", RenderingCompare, F,
    "只读比较两次已完成样例的环境、参数、marker单位与原capture证据；不匹配时返回不可比较，不伪造性能提升。")

_FRAME_ID = r"^[a-fA-F0-9]{8}(-[a-fA-F0-9]{4}){3}-[a-fA-F0-9]{12}$"


class FrameIdentity(RequestIdentity):
    requestId: str = Field(pattern=_FRAME_ID)


class FrameStart(FrameIdentity):
    expectedServerLifecycleId: str = Field(min_length=1, max_length=128)
    timeoutSeconds: int = Field(default=120, ge=5, le=600)


class FrameEvents(FrameIdentity):
    offset: int = Field(default=0, ge=0, le=100000)
    limit: int = Field(default=100, ge=1, le=500)
    eventType: str = Field(default="", max_length=128)
    eventPath: str = Field(default="", max_length=512)
    expectedSnapshotId: str = Field(default="", max_length=128)
    queryKey: str = Field(default="", max_length=128)

    @model_validator(mode="after")
    def bind_page(self):
        if self.offset and (not self.expectedSnapshotId or not self.queryKey):
            raise ValueError("Later pages require expectedSnapshotId and queryKey.")
        return self


class FrameSelection(FrameIdentity):
    expectedSnapshotId: str = Field(min_length=1, max_length=128)
    eventIndex: int = Field(ge=0, lt=100000)


unity_frame_debugger_start = plugin_tool(
    "unity_frame_debugger_start", "rendering.frameDebugger.start", FrameStart, F,
    "启动本地 Frame Debugger 单帧会话，自动暂停播放。轮询原 requestId，最后 stop。", starts_work=True, writes=True, idempotent=False)
unity_frame_debugger_status = plugin_tool(
    "unity_frame_debugger_status", "rendering.frameDebugger.status", FrameIdentity, F,
    "观察原帧调试会话、选中事件和窗口身份，ready 后可用 Snapshot 截图。")
unity_frame_debugger_events = plugin_tool(
    "unity_frame_debugger_events", "rendering.frameDebugger.events", FrameEvents, F,
    "分页查询冻结的 Frame Debugger 事件，类型精确匹配，路径包含匹配，续页保留快照与筛选键。")
unity_frame_debugger_select = plugin_tool(
    "unity_frame_debugger_select", "rendering.frameDebugger.select", FrameSelection, F,
    "选中原帧的零基事件，等待 status 变为 ready 再读取详情。", writes=True, idempotent=False)
unity_frame_debugger_details = plugin_tool(
    "unity_frame_debugger_details", "rendering.frameDebugger.details", FrameSelection, F,
    "只读已选中的原帧事件。仅 detailsAvailable=true 时使用数值。")
unity_frame_debugger_stop = plugin_tool(
    "unity_frame_debugger_stop", "rendering.frameDebugger.stop", FrameIdentity, F,
    "结束指定 Frame Debugger 会话，核对 cleanup 和原暂停状态。", writes=True, idempotent=False)
