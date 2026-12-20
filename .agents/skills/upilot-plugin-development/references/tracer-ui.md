# 临时 UI 追踪

检查 MonoHookController.Ui、UiTraceCatalog、可选 UGUI/UGUILayout 与 monohook_ui_contract。按[UI 追踪指南](../../../../skills/upilot-tracer/references/ui-properties.md)冻结目标、子树、属性能力与采样预算。分开报告真实托管调用的栈与独立差值采样。显示过滤不能改变采集契约。保留 sampleDeltas 默认关闭和采样超限证据。

以真实组件验证 setter、动画或原生变化、子树增删、超时停止和卸 Hook。核实原全局 master、auto-inject、已有点与用户配置，单次未命中不能证明未修改。

## 证据完整性

按精确属性和重载分别列出可追踪调用、仅采样、不可用和未知及其原因，验证实际命中。UI 和 MCP 经同一 Controller。临时诊断沿用共享 sink 的过滤与容量，独立报告丢弃、清空、消费及时间片超限。采样事件只附观察时刻与已知值。冲突不抢占，安装中途失败逆序清理，重复请求不续期。停止检查句柄和订阅清零。卸载失败保留占用，不能把停止请求当作恢复成功。
