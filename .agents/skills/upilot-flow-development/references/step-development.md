# 新增内置 Step

从 [作者 API](../../../../Editor/Flow/Editor/Authoring) 选择与副作用匹配的只读、对象、分阶段或资源基类。声明稳定 Step ID、参数、输出、能力和焦点要求。Schema 默认值与实现共用准备视图，保留已有覆写。注册检查从 FlowRegistryIntegration.Capabilities 追到实际宿主。

先验证非法组合无执行副作用，再用实际接收器验证一次执行、取消、期限和释放。同步[两个目录](catalog-maintenance.md)和[使用指南](../../../../skills/upilot-flow/references/flow-step-authoring.md)。对示例检查正确输出和错误路径负对照。
