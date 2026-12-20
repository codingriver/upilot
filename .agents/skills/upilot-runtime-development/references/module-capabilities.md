# UPilot 模块能力视图

从主窗口打开「高级设置」，选择「MCP 工具」页签进入本页。使用两列 TreeView 展示模块和公开 MCP 工具。模块按现有启用状态显示。模块和工具可搜索、筛选和展开。工具右键可复制真实 MCP 名称。工具名优先采用维护的中文标题，缺失时显示真实名称。真实名称和执行端在 tooltip 中显示，执行端不进入表格和详情。页面只读，现有注册、配置、启停、执行与客户端协议沿用原实现。

Server 从正式 ToolManager 读取完整工具集合，以 REGISTRY 补足展示归属、执行条件和执行位置。工具摘要不含 schema。工具以真实名称标识，模块以稳定 ID 标识。Python 工具按用途与 Unity 工具一同分组。缺失描述记录可见，无法确认的执行端和状态保持未知。Unity 模块状态来自已有观察接口，Flow Provider 仅提供依赖信息。已注册和可调用性不是同一状态。

内部协议 v1 使用既有已认证 WebSocket。`module_view.get` 和 `module_view.snapshot` 为固定只读 event，按请求 ID、连接代次和 Server 生命周期关联。清单按名称排序，每页至多 128 条且不超过 512 KiB。取得同一 revision 的全部分页后才替换清单，一次读取总期限 10 秒。活动页每两秒读取一次观察结果，只有 revision 变化时传输清单。离线保留窗口上次完整清单并标记为历史。旧 Server 保留现有功能，能力页展示本地事实并提示协议不支持。页面关闭丢弃窗口内缓存。

界面在 Layout 接纳不可变视图。绘制路径读取快照，无文件或网络访问。使用 Unity 2022 和 Unity 6.2+ 的原生 TreeView 类型别名。新版能力页不参与设置草稿与保存。

定向验收覆盖正式工具集合和 schema 不变、超过 200 个工具的完整分页、声明缺失、错误版本和旧连接、历史快照、关闭模块保留、Python 工具和真实名称 tooltip。Python 定向 pytest 与规范 Unity 工程 EditMode 分开记录，Unity 2022 为选定的兼容矩阵。

入口为 [ModuleView](../../../../Editor/Core/ModuleView)、UPilotBridge.ModuleInventory 和 [tool_inventory.py](../../../../upilotserver~/src/upilot_mcp/tool_inventory.py)。结合 test_tool_inventory.py 验证同 revision 全页替换、漏页、乱序旧代次、断网和不支持协议的表现，核对正式 tools/list 与只读工具清单。
