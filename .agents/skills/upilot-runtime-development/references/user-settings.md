# 用户设置的保存边界

按[用户级配置规则](../../../../AGENTS.md#user-wide-general-configuration)追踪 UPilotUserPreferences、UPilotUserSettings、端口登记与 GitHub 客户端。区分草稿、已验证基线、运行期默认值和待刷新认证。字段掩码读取最新文档，只核对本次提交字段，进程内写锁覆盖合并、原子替换和严格回读。打开窗口或 Token 测试不会保存。

在隔离目录覆盖未知字段、并发登记、焦点刷新、损坏 JSON、清空 Token、回读缺失及认证刷新失败。对比持续故障和恢复时缓存失效次数、红色聚合日志和脱敏。Python 对照 test_settings_memory.py。项目与用户配置边界见[配置归属](../../upilot-development/references/configuration.md)。
