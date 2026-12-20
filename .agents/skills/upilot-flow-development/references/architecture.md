# 变更入口

[Flow](../../../../Editor/Flow) 的 Contracts、Core、Selectors 和 Yaml 保持纯程序集。Editor/Authoring 管理作者 API 与发现，UPilotIntegration 中的 Registry、ExecutionService 和 HostBinding 连接 Unity。Runner、官方 MCP、C# 与 YAML 是同一执行链的客户。

从受影响的 Case 来源追到 PlanCompiler、StepExecutor、主线程宿主、存储和结果投影。Core 行为用共享包 Editor/Core/Flow 测试，宿主切换用 Editor/Integration，实际输入另用 PlayMode 或原生 Flow。
