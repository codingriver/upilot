# Editor 窗口与输入

检查 UPilotMainWindow、StatusWindow 及功能页的打开、Layout、Repaint、焦点、关闭和重载。输入事件只提交一次命令，重绘消费快照。耗时工作与 IO 从绘制中移出，窗口取消订阅后拒绝旧回调。区分待确认、历史、错误、忙与可执行。

[能力页](../../upilot-runtime-development/references/module-capabilities.md)只读，[设置页](../../upilot-runtime-development/references/setup.md)保留草稿，窗口打开不等于命令成功。验证关闭重开、域重载、重复点击、缓存过期及未保存输入。焦点和输入按[执行约定](../../upilot-flow-development/references/focus-and-input.md)处理。
