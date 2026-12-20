# 输入、焦点与高亮

核对 FlowFocusPolicies、[焦点矩阵](../../../../skills/upilot-flow/references/flow-focus-matrix.md) 和真实前台、窗口、面板与控件身份。序列中避免另一个窗口操作抢焦点。双窗口拖放要分别验证源、目标、载荷和实际 perform。运行时单指针见[手势](runtime-ui.md)。

Windows 焦点诊断保留原错误码。跨线程激活前一轮回读所有已按下的虚拟键，按 `MOUSE_BUTTON_HELD` 和 `KEYBOARD_KEY_HELD` 汇报。前台线程可读的鼠标捕获回执标为 `MOUSE_CAPTURED`；两个可读句柄不同标为 `MOUSE_CAPTURE_CHANGED`，保留各自线程。前台曾匹配原目标，结束时读到另一窗口才标为 `FOREGROUND_LOST`。这些证据沿原异常和 Flow 报告传播，键码采用短时状态回读，捕获读取失败记录为未知。获取后的校验和激活权限仍由原调用维护。

TargetHighlight 的预览耗用原期限，跳过、取消、画出都不能代替业务接收。按[示例合同](../../../../Samples~/UPilotFlow/README.md)检查无头、离屏、时限不足和恢复。强焦点测试占用独立桌面时段。
