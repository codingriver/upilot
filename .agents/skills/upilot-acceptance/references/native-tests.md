# 原生测试选择

先按[验证映射](validation-map.md)定位夹具、程序集和依赖，再用 unity_test_list 核对实际匹配的选择域、快照和叶节点。按[原生工作流](../../../../skills/upilot-mcp/references/native-tests-builds.md)传递精确选择，正式验收见[任务流程](acceptance.md#native-package-acceptance)。EditMode、PlayMode 分开记录。

核对原 Task、runGuid 和结果身份，区分零匹配、未执行、跳过、Runner 结束、清理和证据核验。遇观察超时继续追踪原工作。确认未释放资源与当前实际占用。
