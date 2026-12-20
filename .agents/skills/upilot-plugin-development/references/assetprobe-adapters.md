# 适配器边界

| 功能族 | 当前实现与边界 |
|---|---|
| Sprite 批量替换 | GUID + localFileId 精确匹配；普通、嵌套、Variant 与已有 override；预览、重新选择、单次提交、正常保存回读、结果分页、取消、目标与日志定位 |
| 引用和修复 | 原值多映射不级联；明确 Missing 字段赋值；按真实 YAML fileID 定位 Missing Script 并展示丢失内容；指定属性 Apply/Revert；Collider Is Trigger |
| Prefab、Scene、组件 | 指定字段与对象；重名报错；根改名走资产移动；Scene 仅明确已保存对象，内存 Undo 与独立保存；隐式依赖增删及被引用组件删除阻止 |
| Importer | Texture 显式字段与平台字段；清除 override 独立；Model Read/Write、材质导入模式、动画开关；正常重导入后核验设置与产物身份 |
| 资源整理 | 注册模板创建、原始字节复制与新 GUID、移动/重命名、删除；已知清单外直接引用阻止删除 |
| 执行动作 | Reimport、SpriteAtlas Pack、两个内置验证器和项目动作 SDK；冻结类型参数、效果、模式、执行预算和导入/编译/外部调用声明 |
| 特定组件 | AnimationClip 指定 Sprite 对象曲线且关键帧时间不变；Selectable 指定状态 Sprite；Tilemap 指定格子 Tile 引用，不改共享 Tile 资产 |
| Flow | 7 个 Step、Sprite 替换验证报告与 Texture 导入验证报告两条内置配方；原父子身份与预算、一次执行、no-op 分支和技术资源释放 |
| 导航 | 审计候选到修复参数预填、结果对象定位、日志位置、Project/资源工作台入口；UGUILayout 仅导航并阻止竞争文档写入 |

- Sprite 首次非空赋值仅允许计划冻结的 m_WasSpriteAssigned 从 false 变为 true，保留尺寸和其他字段。通用引用、Override 与 Scene 路径同样核对。区分原始持久 ID 和序列化时引用内部的瞬态字段。
- Missing 修复要求确切组件和字段证据。Apply/Revert 分开选择，来源文件不得自动纳入。空 Prefab 根名必须与目标名相符，已有根改名走移动。复制仅替换 meta 中预先冻结的新 GUID，回读原内容与引用。
- Scene 只编辑明确选中的已保存场景对象，保存单独执行。删除已知存在清单外直接引用时阻止，动态加载、字符串和 Addressables 覆盖保持未知。
- Model 生成表的变化逐项关联允许的材质和动画产物，其他子资源身份保持。项目动作声明参数、效果、模式、预算与导入、编译、外部调用；无 dry-run 只做参数预检。检查原导入和编译的权威结果。验证无变化配方、覆盖不完整与迟到 IO。

## 项目动作与配方

动作需要显式注册并评审实际副作用。校验器、Reimport 和 Atlas Pack 分别核对目标、输出、平台与覆盖范围。动作运行在 Editor 进程内，目录声明无法隔离任意回调。配方冻结步骤版本、输入和授权范围，后续步骤只绑定已核实的 GUID 与产物，禁止重新读取 Selection 扩大目标。Execute 只提交一次，Poll 观察原任务。检查父级取消、子任务清理和原导入或编译回执。
