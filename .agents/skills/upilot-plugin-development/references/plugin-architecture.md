# 插件接入

检查 [IEditorExtension 和管理器](../../../../Editor/Core/Plugins)、Editor/Optional 的 Integration、Flow 和特定 SDK 适配程序集。核心只依赖通用合同，业务插件可独立编译。AssetProbe、Memory Explorer、UGUI Layout、Rendering Diagnostics 的用户开关默认关闭，保存才生效。运行开关与 UPILOT_DISABLE_* 编译排除分开。每个插件的窗口可在无 Server 时独立工作。

核对扩展发现、注册、卸载和重复加载的一致性。检查缺可选包时基础程序集、独立能力查询、菜单和已打开窗口。停用后停止新工作，按原契约处理已持有的资源。
