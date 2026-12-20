# 先确认测试对象

按[项目与端点](acceptance.md#project-and-endpoint-selection)从仓库根解析 Tests~/UPilotTest，核对 Packages/manifest.json 本地包和 testables、实际 Editor 版本、工程配置的 HTTP 端口与返回的完整绝对路径。Unity 2022.3 仅按明确选择使用 UPilotTest2022。分别读取实际工程规则，保留其业务段落。

核查运行进程、握手和源码部署。连接就绪只证明本次连接。若原生工具未注入，用验收流程的 p0_acceptance_call.py；集成同步离线时只按[安装流程](../../../../skills/upilot-setup/references/installation.md#complete-integration-synchronization)执行。
