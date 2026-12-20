# 占用与释放

使用 [UPilotEditorWorkAdmission](../../../../Editor/Core/Plugins/UPilotEditorWorkAdmission.cs) 观察现有宿主占用，在同一主线程轮次接纳。Flow 子任务只在当前合法 Step 回调内捕获 FlowWorkAuthorization，核验 run 与 instance，排除本次 Flow 的自身占用并取得剩余预算。请求中携带的 ID 本身不能授予资格。

分别测试宿主忙、未知、并发请求、超时后原生回调迟到、窗口关闭和禁用。取消回执与实际原生工作结束分别观察。释放未确认的占用应按模块约定保留。
