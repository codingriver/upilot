# 授权检查

核对 [automation_authorization.py](../../../../upilotserver~/src/upilot_mcp/automation_authorization.py)、user_settings 和项目 config。显式空选择保留，旧版全选不自动扩张。区分项目写入、用户自动化 scope、队列软停止和维护身份。工具按实际副作用判断写权限，预览和应用分别核对目标、读回及令牌。

验证直接入口、代理和包装任务不会绕开叶操作限制，覆盖工程不匹配、配置热刷新、过期令牌及授权撤销。保持令牌脱敏，区分分页游标、空 schema 默认值和真实凭据。按 test_request_origin.py、test_settings_memory.py 及相关业务用例验证。
