# AssetProbe 审计与工作台

保留 Codingriver.AssetProbe.Editor、公开类型、GUID 和 GUI 偏好。单一插件、开关与窗口。工作台菜单由已保存状态决定，菜单不可用时从插件卡片打开。关闭后仍可发现工具和查询目录。入口见[扫描器](../../../../Editor/AssetProbe/Core/Execution/Scanners)、[工作台](../../../../Editor/AssetProbe/Features/Workbench)与[审计指南](../../../../skills/upilot-assetprobe/references/asset-audits.md)。

## 扫描契约

- 一个项目只有一个 GUI/MCP 扫描所有者；忙时拒绝，不建立队列。仅稳定 EditMode 受理。复用既有 Flow/Test/Build 占用事实，不另建全局 FSM。
- 受理时冻结参数、规则深拷贝、资源/子资源身份、场景集合、可选 Provider 能力、原始超时预算。MCP 不读取 GUI 草稿或 EditorPrefs。
- 总预算默认 600 秒，范围 60–7200 秒；最后 30 秒用于清理和报告，各 15 秒。每帧 8 ms/200 步为协作调度目标，不能抢占一个 Unity 原生调用或操作系统文件 IO。
- 编译、导入失效、模式切换、域重载中断原扫描；不恢复或重放。普通 Bridge 重连不改变扫描身份。服务 lifetime 更换仅撤销该服务受理的 MCP 扫描。
- 调用方提供 UUID `scanId` 与 `expectedServerLifecycleId`。同 ID 同输入观察原受理，不同输入冲突。Unity SessionState 保留最多 128 个本 Editor 进程的受理摘要（上限 256 KiB），跨域重载只用于拒绝重放/报告 interrupted，不保存请求队列或恢复执行。
- 执行结果、覆盖度、发现项、资源清理和报告验证分开表达。缺 UGUI Provider、无法读取文本、扫描失败或未完成候选不能显示完整覆盖。资源清理未验证仍保留占用。
- 终态结果快照不变，默认每页 200、上限 1000；游标绑定扫描快照、筛选、排序、页大小与 Editor 会话。汇总沿用各审计的 Prefab 来源约束；Collider 数量只统计 Collider 行。
- 报告写入 `Logs/UPilot/Reports/AssetProbe/<scanId>/report.json`，同目录原子发布、读回 SHA256 验证，清理确认后才登记保留期。报告只供历史观察，不用于恢复任务。单报告上限 64 MiB；报告 IO 尚未终止时明确保留 `workerPending`，预算耗尽不能冒充物理终止。

## 身份、存储与生命周期边界

- 资源身份使用 **GUID + localFileId**，路径和名称仅是显示缓存。资源移动后按 GUID 重新解析；精确子资源已删除或 localFileId 不匹配时返回失效，不能退回同文件的主资源冒充原对象。
- GUID 单独输入用于定位主资源；需要定位具体 Sprite 等子资源时使用 `GUID:localFileId`。场景中的非持久化 GameObject 不作为工作台收藏对象。
- 偏好通过 `AuditEditorPrefs` 的 `Workbench/Entries` 存储，按当前项目和当前 OS 用户隔离，不作为团队共享配置，也不写资源文件或用户通用设置文档。
- 存储格式版本为 1，限制记录数量及文档字符数。读取异常、格式错误或版本不兼容时保留现有列表，禁止覆盖不可读文档；写后要求原字符串精确读回，再推进内存快照。失败产生可见 Error/Exception，不自动修复或自动重试。
- **最近访问仅在工作台页面实例已经创建且尚未释放、AssetProbe 窗口仍打开、插件启用时记录。** 切到同窗口内的其他审计页面不等于销毁工作台实例；从未创建工作台页面时没有全局历史监听。关闭窗口会解除订阅，停用插件立即由入口门禁停止记录，窗口禁用分支释放页面。
- 页面同时订阅 `Selection.selectionChanged`、`EditorApplication.projectChanged` 和存储变更；`Dispose` 幂等解除订阅并清理显示缓存。
- 常规绘制读取有界视图快照与缓存；显式刷新只验证收藏/历史集合中的身份，不执行项目全量扫描。失效精确子资源可在刷新或显式操作时发现。

## 目录清理候选（CleanupCandidates）

工作台「依赖分析 → 清理候选」和 MCP 使用同一个只读扫描器。调用 `unity_assetprobe_scan` 时设置
`auditType="CleanupCandidates"`，`scope={"kind":"AssetFolder","folder":"Assets/Example"}`，
`options={"keepPaths":["Assets/Shared"],"reviewPaths":["Assets/Example/Dynamic"]}`。
保留和待核查项可使用资产、目录的项目路径或 GUID，空数组表示未声明。
算法检查 Assets 和 Packages 中已导入文件的直接依赖并传播至下游。范围外的引用进入待核查；
成组或循环的内部引用可以同时列为候选。保留优先于待核查。
字符串加载和 ProjectSettings 等额外根未自动解析，覆盖报告标注缺口。
使用原 scanId 调用 status 和 results。结果类型为 Retained、NeedsReview 或 CleanupCandidate，
每行提供 Guid、AssetPath、FileSizeBytes（源文件字节）、Detail 和 DependencyPath。
删除为独立操作：选中的候选 Guid 交给 `unity_assetprobe_asset_delete_preview`；
若改变选择需重新预览。结果快照不会自动删除任何资产。

## DependencyManifest 多入口依赖清单

工作台导入每行一个 GUID 或资产路径的文本。MCP 使用 scope.kind=AssetSet、options.rootAssets。分批调用 AssetDatabase.GetDependencies(paths, true)，按路径去重。Root、Dependency、Unresolved 分别表示入口、依赖和未解析入口。FileSizeBytes 为源文件字节数，目录型和无物理文件的内置资产用 -1 表示未知。CSV 按大小降序导出。

用 test_assetprobe.py 和共享包 Editor/AssetProbe 检查边界，包括子资源删除、循环依赖、文本不可读、失效游标、窗口关闭后的订阅释放和取消后报告。
