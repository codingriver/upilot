"""Memory Explorer tools: no implicit import, capture, retry or snapshot ownership."""
from typing import Literal
from pydantic import Field
from .editor_plugin_common import PluginModel, EmptyRequest, StartIdentity, plugin_tool


class MemoryStart(StartIdentity):
    requestId: str = Field(pattern=r"^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$")
    kind: Literal["import", "open", "capture", "compare", "roots", "duplicates", "export", "query", "object"] = "import"
    path: str = ""
    snapshotId: str = ""
    snapshotBId: str = ""
    leaseId: str = ""
    leaseBId: str = ""
    view: Literal["overview", "native", "managed", "types", "nativeTypes", "delegates", "delegateTargets", "gcHandles", "staticFields", "heaps"] = "native"
    filter: str = Field(default="", max_length=1024)
    sort: str = Field(default="size", max_length=64)
    objectKey: str = ""
    mode: Literal["fields", "bytes", "connections"] = "fields"
    offset: int = Field(default=0, ge=0)
    count: int = Field(default=64, ge=1, le=65536)
    pageSize: int = Field(default=100, ge=1, le=500)
    direction: Literal["incoming", "outgoing"] = "incoming"
    outputPath: str = ""
    format: Literal["csv", "mem", "heap", "json", "upmem"] = "csv"
    delimiter: Literal[",", ";", "\t", "|"] = ","
    target: Literal["Editor"] = "Editor"
    timeoutSeconds: float = Field(default=600, ge=1, le=7200)
    maxDepth: int = Field(default=64, ge=1, le=64)
    maxNodes: int = Field(default=100000, ge=1, le=100000)
    maxPaths: int = Field(default=20, ge=1, le=20)
    maxInputBytes: int = Field(default=2147483648, ge=1, le=2147483648)
    allocationLimitBytes: int = Field(default=536870912, ge=1048576, le=536870912)


class MemoryTask(PluginModel):
    taskId: str = Field(min_length=1, max_length=128)


class MemoryResults(MemoryTask):
    cursor: str = Field(default="", max_length=4096)
    pageSize: int = Field(default=100, ge=1, le=500)


class MemoryLease(PluginModel):
    snapshotId: str = Field(min_length=1, max_length=128)
    leaseId: str = Field(min_length=1, max_length=128)


class MemoryAcquire(StartIdentity):
    snapshotId: str = Field(min_length=1, max_length=128)


unity_memory_capabilities = plugin_tool("unity_memory_capabilities", "memory.capabilities", EmptyRequest, "memory-explorer",
    "只读查询 Memory Explorer 启用状态、离线格式和当前采集 Provider；不启用插件，不采集。")
unity_memory_start = plugin_tool("unity_memory_start", "memory.start", MemoryStart, "memory-explorer",
    "启动明确的内存导入/采集/比较/根路径/重复候选/导出任务。固定 UUID 和首次 Server lifetime；丢失回执查询原 taskId，不重采。快照与租约分别标识，结果保留覆盖限制。", starts_work=True, idempotent=False)
unity_memory_status = plugin_tool("unity_memory_status", "memory.status", MemoryTask, "memory-explorer",
    "观察原内存 taskId 的状态、固定期限、worker 与资源释放；接受取消或超时不证明底层采集结束。")
unity_memory_results = plugin_tool("unity_memory_results", "memory.results", MemoryResults, "memory-explorer",
    "读取原内存任务的冻结分页结果；cursor 绑定原查询。未知/部分覆盖不得当成完整引用图或泄漏证明。")
unity_memory_cancel = plugin_tool("unity_memory_cancel", "memory.cancel", MemoryTask, "memory-explorer",
    "取消本 Server owner 的原内存任务；继续观察同一taskId，不重放采集。")
unity_memory_query = plugin_tool("unity_memory_query", "memory.query", MemoryStart, "memory-explorer",
    "在明确snapshotId/leaseId上创建有预算的查询，返回原taskId后分页。禁止主线程无限扫描。", starts_work=True, idempotent=False)
unity_memory_object = plugin_tool("unity_memory_object", "memory.object", MemoryStart, "memory-explorer",
    "查询快照局部objectKey及字段/引用，必须提供本owner租约；不能跨快照按地址认定同一对象。", starts_work=True, idempotent=False)
unity_memory_open = plugin_tool("unity_memory_open", "memory.acquire", MemoryAcquire, "memory-explorer",
    "为热驻留snapshotId获取本owner独立租约；不复用其它客户端lease。", starts_work=True, idempotent=False)
unity_memory_close = plugin_tool("unity_memory_close", "memory.close", MemoryLease, "memory-explorer",
    "幂等释放本owner精确lease；不释放其它owner，最后一个租约关闭后释放缓存。")
