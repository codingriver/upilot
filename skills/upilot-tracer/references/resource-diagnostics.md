# UPilot Tracer 资源与 Editor 流水线诊断

UPilot 追踪器可按需观察资源导入、资源加载、场景、AssetBundle、编译、程序集重载和 BuildPlayer。它记录调用与观察事实，不会主动导入、加载资源、编译、构建或切换模式。本文中的接口目录是候选覆盖范围；当前 Unity 版本的实际支持情况、安装结果和逐方法 coverage entries 才能证明本次覆盖。

先按本 Skill 的[追踪流程](monohook-tracing.md)确认任务范围、保存配置并在结束时恢复。以下目录用于选择点位和解释证据，实际覆盖以本次状态为准。

## 使用方式

在 `UPilot > 追踪器` 中选择需要的点位，再显式应用。新增点位、堆栈和 Console 输出均默认关闭；新增 Providers 只支持 `PassThrough`，保持原调用的参数、返回值、异常和次数。记录路径失败不能阻断原业务调用。

建议先从以下组合开始：

| 诊断目标 | 建议启用 |
| --- | --- |
| 谁反复请求重导入 | `assetImport.importAsset`、`assetImport.saveAndReimport`，再按需增加 callbacks |
| 哪个导入回调慢或重入 | `assetImport.callbacks`、`assetImport.allAssets`、`assetImport.scriptedImporter`、`assetImport.batch` |
| Resources 加载与释放 | `resources.load`、`resources.loadAsync`、`resources.unloadAsset`、`resources.unloadUnusedAssets` |
| 场景请求与实际通知 | `scene.loadAsync`、`scene.unloadAsync`、`scene.loaded`、`scene.unloaded` |
| Bundle 请求耗时与调用来源 | 对应的 `assetBundle.loadFrom*`、`assetBundle.loadAsset*` 和 unload 点位 |
| 编译、重载、构建结果归因 | `editor.compilation`、`editor.assemblyReload`、`editor.buildPlayer` |

优先按资源路径、点位、方法、阶段和模式过滤；只给少量选定点位启用堆栈。批量导入可能产生大量回调，需同时查看丢弃计数、路径截断和 Worker 覆盖状态，不能把没有事件当作没有发生。

MCP 使用现有 `unity_monohook_tracing_status/configure/events`，不新增另一套追踪配置入口。`configure` 的 `apply=false` 只保存配置；`apply=true` 才应用。诊断前保存原配置，结束后恢复。只读查询不会开启追踪或安装 Hook。

窗口及 MCP 的 `summary` 只汇总当前末尾最多 2048 条缓存事件，最多列出 20 行热点；请求数按实际 requestId 去重，记录回调内再次请求导入的次数。批次和 all-assets 回调分别保留一条聚合记录，不把批次耗时复制到数组中的每个路径；行的 `maxPathCount` 表示单次观察的最多路径数。调用耗时包含子调用，不能把不同行当作互斥耗时直接相加。结合 `windowTruncated`、丢弃数和路径截断数判断统计范围；这不是全项目历史统计。完整 JSON 搜索只在当前缓存查找并最多显示最近 100 个匹配，详情可复制。

## 支持目录

### 资源导入

| 点位 ID | 入口与范围 |
| --- | --- |
| `assetImport.callbacks` | Unity 非泛型实例回调分发中实际存在的 AssetPostprocessor 回调；记录真实回调签名、类型和资源路径 |
| `assetImport.allAssets` | 实际静态 `OnPostprocessAllAssets` 的四数组或四数组加 `didDomainReload` 签名 |
| `assetImport.scriptedImporter` | 当前已加载的实际 `ScriptedImporter.OnImportAsset` override；继承实现去重，不 Hook 抽象基类 |
| `assetImport.importAsset` | `AssetDatabase.ImportAsset(string, ImportAssetOptions)` 共同入口；避免对一参数转发包装重复计数 |
| `assetImport.saveAndReimport` | `AssetImporter.SaveAndReimport()` 请求及调用来源 |
| `assetImport.refresh` | `AssetDatabase.Refresh` 候选入口，必须通过当前版本的安全检查；无安全托管方法时显示 Unsupported |
| `assetImport.batch` | Unity 内部 `PostprocessAllAssets` 批次边界与路径数组 |

泛型回调分发及其返回值回调（例如 `OnAssignMaterialModel`）不在实例回调覆盖内。内部入口依赖 Unity 版本，签名变化或没有可安全替换的托管方法时明确跳过，不降级到 Native、InternalCall 或 Injected 方法。

批次记录分别保留导入、删除、移动后和移动前路径，移动数组按原顺序配对。内部批次额外的 added 参数不会改变四组公共路径的含义。路径数组先复制再记录，统一保留总数和截断标志；单条事件最多保留 256 个路径。

ImportAsset 的 `beforeValue` JSON 保留 options 名称和数值。批次 JSON 保留各路径数组数量；内部六参入口才有有效的 added 数量，使用 `hasAddedAssetCount` 区分。`didDomainReload` 只有实际存在 bool 参数时才可知，使用 `hasDidDomainReload` 区分；四参回调不能把缺失参数解释为 false。

### Resources、场景与 AssetBundle

| 点位 ID | 入口与参数摘要 |
| --- | --- |
| `resources.load`、`resources.loadAll`、`resources.loadAsync` | 对应 `string, Type` 非泛型共同入口；包括转发到此处的短重载与泛型调用，记录 key 和请求类型 |
| `resources.unloadAsset` | 卸载调用；在对象仍有效时取得标识和资源路径 |
| `resources.unloadUnusedAssets` | 返回的异步操作及其完成观察 |
| `scene.load`、`scene.loadAsync` | 场景名称或索引及 LoadSceneParameters；按版本发现可用的 LoadableSceneId 异步入口 |
| `scene.unloadAsync` | 名称、索引或 Scene 的可用安全托管入口 |
| `scene.loaded`、`scene.unloaded`、`scene.activeChanged` | SceneManager 官方事件；独立记录场景路径和模式/切换事实 |
| `assetBundle.loadFromFile`、`assetBundle.loadFromFileAsync` | 文件路径、CRC、offset 等实际入口参数 |
| `assetBundle.loadFromMemory`、`assetBundle.loadFromMemoryAsync` | 内存长度与参数摘要，不复制或输出资源字节 |
| `assetBundle.loadFromStream`、`assetBundle.loadFromStreamAsync` | Stream 类型与参数摘要，不读取、seek 或调用其自定义 ToString |
| `assetBundle.loadAsset`、`assetBundle.loadAssetAsync` | `string, Type` 非泛型共同入口，记录 Bundle 内 key 和类型 |
| `assetBundle.unload`、`assetBundle.unloadAsync` | 实际入口及卸载参数，异步入口仍需安全托管方法 |

Bundle 创建优先使用安全托管共同入口，旧版仅尝试可检查的公共候选。Stream 共同入口可能位于公共参数校验之后，此时校验阶段的异常不在该入口覆盖内。每个入口的缺口以 coverage reason 为准。

Resources key 和 Bundle 内部 key 不是 AssetDatabase 路径；不能据此伪造 `assetPath`。返回数组只记录数量等摘要，不展开每个资源。

### 编译、重载与构建

| 点位 ID | 事实来源与语义 |
| --- | --- |
| `editor.compilation` | 官方 `compilationStarted`、`compilationFinished`、`assemblyCompilationStarted`、`assemblyCompilationFinished`、`assemblyCompilationNotRequired`；同时观察 UPilotCompileService 已提交的不可变快照 |
| `editor.assemblyReload` | 官方重载前边界，以及同一进程新 Domain 的一次重载后观察 |
| `editor.buildPlayer` | `BuildPipeline.BuildPlayer(BuildPlayerOptions)` 共同入口和实际返回的 BuildReport |

编译公共事件和 Core 提交快照是不同事实来源：前者只表示通知已被观察，后者保留 owner 的 phase、operation、验证和持久化证据。`compiler_finished` 仍可能是非终态，`VerificationPending=true` 或 `ErrorsVerified=false` 都不能表示编译验收成功。追踪器不完成验证、不改编译状态，也不参与服务连接或 admission 判断。

Unity 程序集编译事件与实际编译异步。回调之间只可测量**观察区间**，放在 details 的 `observedIntervalMilliseconds` 和 `intervalKnown`，不能当作编译器耗时。没有匹配开始事件时区间未知。`assemblyCompilationNotRequired` 不表示全局编译成功。

程序集完成事件还保留最多 64 条诊断的 type、message、file、line 和 column。`diagnosticCount` 是原总数，`diagnosticsTruncated` 表示条目是否截断；每条 message 最多 4096 字符、file 最多 1024 字符，并分别保留文本截断标志。错误/警告计数仍遍历完整原始列表，不能把记录限额当作没有更多诊断。

重载前仅保存已经接受的一次边界观察。新 Domain 核对进程、旧 Domain 和边界标识后消费记录并完成一次观察；不因此恢复 Provider、Hook、配置或其他观察器。重载边界观察区间同样不是编译耗时，也不证明错误验证完成。

BuildPlayer 的请求摘要包含 target、outputPath、options 和 sceneCount。结果使用实际 BuildReport 的 succeeded、failed、cancelled 或 unknown；异常保持 exception，空报告保持 unknown。报告摘要包括实际平台、输出路径、总耗时、总字节数、错误和警告数。最多展开 64 个构建步骤，每步 4 条消息，每条文本最多 256 字符并标记截断。Unity 的 `steps` 属性一次返回全部步骤数组；上述限额限制记录输出，不能限制 Unity getter 本身的数组分配。诊断读取失败不能伪造构建成功，追踪器不会自动再次构建。

## 事件、耗时与因果关系

| 字段 | 含义 |
| --- | --- |
| `spanId`、`parentSpanId` | 当前观察及同线程同步嵌套关系；不能跨未知线程或进程补造父关系 |
| `requestId` | 追踪到的导入请求标识；同路径的重复请求仍有独立身份 |
| `batchId` | 已观察导入批次的 span；不是 WriteBatch ID |
| `compileOperationId`、`reloadId` | Core 编译 owner 已提交的对应标识（有来源时才填写） |
| `observationSource`、`causality` | 区分 API、callback、batch、官方事件与异步完成，以及可证实的关联 |
| `processId`、`domainId`、`threadId` | 实际观察来源；Worker 合并时保留原来源，不改成主 Editor |
| `durationMilliseconds` | 已观察托管调用入口到返回/抛异常的区间；不是整个异步作业时间 |
| `asyncDurationMilliseconds` | 同一次请求入口到观察到 AsyncOperation.completed 的区间 |
| `result`、`exceptionType`、`exceptionMessage` | 实际返回、异常或观察状态；通知已到达不等于业务成功 |
| `assetPath`、四组路径数组、`pathCount`、`pathsTruncated` | 路径事实、原总数和记录限额 |

只有实际 `SaveAndReimport → ImportAsset` 同步转发且路径一致时共享请求标识，并标记 `forwarded`。回调内再次请求导入是新请求，保留 parent span；不按相同路径或接近时间合并。没有可证实的异步或跨进程关联时明确保持未知。

异步 API 先产生返回事件，非空请求对象标记 `pending`；观察到其 completed 后产生同一 span 的 `completed_observed` 事件。此状态不证明资源存在或加载成功。不会读取 ResourceRequest.asset、AssetBundleRequest.asset 或 AssetBundleCreateRequest.assetBundle，不轮询/等待，不改 priority 或 allowSceneActivation。卸载点位或关闭追踪后停止接受新的完成观察；失效前已接受的后台记录仍可从队列投递，不能据此声称原操作被取消。

SceneManager 官方事件、原始编译事件和 Core 观察不会根据路径或时间推断它们属于某个加载/导入请求。Core 自己的 requestId、writeBatchId 留在编译 details，不冒充追踪器的请求或批次标识。

## Import Worker 覆盖

主 Editor 的成功安装不证明所有 Import Worker 已覆盖。应用导入点位后，项目内 `.upilot/tracing` 保存本次应用回执；正常初始化的 Worker 在原有自动注入总开关和 Domain Reload 时机开关均允许时，才尝试安装回执中指定的 PassThrough 点位。不会为追踪启动或重启 Worker，也不会补录安装前事件。

Worker 写入有上限的 JSONL 以及实际安装确认，主 Editor 按来源合并。当前单个 Worker 事件文件上限 4 MiB，每次 capture 最多接受 32 个 Worker Domain 的 writer，单次 Pump 读取预算为 256 KiB；达到来源数、字节或其他预算上限时明确保留覆盖缺口，不能当作完整收集。超限、读取失败和不支持的点位必须保留诊断。关闭追踪、卸载、退出或 Domain Reload 清理当前观察和 Hook，不能借回执恢复一次手动安装。

点位或堆栈配置改变后产生新的应用回执，现有 Worker 不会热更新；它停止使用不匹配的旧回执，等待正常的新 Domain 或新进程初始化。不会强制 Domain Reload。Worker 的局部调用栈不能还原主 Editor 的请求栈，也不能凭资源路径或时间建立跨进程因果关系。

状态与 MCP 结果中的 Worker 摘要应同时看 `coverage`、`processScope`、`confirmedWorkers`、`processes`、`sourceDropped`、`readFailures` 和 `earliestEventsCovered`。`partial` 只代表已确认来源的部分覆盖；未知 Worker、未确认进程以及安装前的事件始终不在已证明覆盖范围。没有捕获到事件不等于导入没有发生。

## 实现与验证边界

新增方法 Providers 经过统一托管方法体、签名、泛型、占用和安全长度检查；无安全入口时报告 Skipped/Unsupported。新增 Providers 不支持业务 Intercept。观察失败用独立的红色 Error/Exception 诊断并按根因聚合，不能再进入追踪 Console 输出或改变业务异常。

测试优先验证目标选择、转发与重复请求身份、路径拷贝/限额、异常隔离、异步退订、不可变编译快照、重载身份和 BuildReport 结果映射。合成测试不等于实际导入/构建覆盖；真实场景的支持状态、Unity 编译和定向 EditMode 结果需分别报告。任何 Hook 安装、自动注入、真实导入、编译或构建仍需相应任务授权。
