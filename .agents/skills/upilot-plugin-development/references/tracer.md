# 物理 Hook 和追踪

从 [Tracing](../../../../Editor/Optional/MonoHook.Tracing) 的 MonoHookCatalog、ProbeOwnership、ProxyFactory 和 ProviderRuntime 追到实际物理安装。按[根 Hook 约束](../../../../AGENTS.md#tracer-provider-implementation)和[Provider 合同](../../../../skills/upilot-tracer/references/provider-development.md)核对支持声明和 PassThrough。校验重入、原方法次数、参数引用、返回、异常和追踪自身故障。

检查 EventBuffer、Scope、WorkerTransport 的丢失计数、过滤和时间开销。区分 Flow 局部方法探针、临时 UI 会话和全局配置。验证共享点释放最后一位所有者、部署失败和卸载失败的证据。
