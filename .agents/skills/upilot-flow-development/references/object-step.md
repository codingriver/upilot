# 对象 Step 与草稿

按[对象上下文](../../../../skills/upilot-flow/references/flow-object-context.md)对照 FlowStepContext、StepCallbackCodec 与 ExecutionDraft。每次 Case 激活隔离，按 occurrence 定位参数视图。静态参数叠加已冻结的声明绑定，再补缺省值。Validate 到 Cleanup 共用该视图，重载只还原已接纳输入。

验证同 ID 多次出现、只读回调写入被拒、草稿失败不会发布、成功且清理核验后才对下游可见。保留字符串回调和公开基类原覆写路径。
