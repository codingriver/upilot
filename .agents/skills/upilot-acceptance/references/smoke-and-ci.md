# 脚本选择

[CI 证据](../../upilot-development/references/ci-evidence.md)定义固定选择与报告。将 Tests~/SmokeTests.json 的目标和 run_smoke_tests.py 的层次对照，先确认请求覆盖范围。普通改动直接选择受影响的 pytest 节点或共享包夹具。Flow 清单使用 flow_test_inventory.py 追踪源与测试项。

核对 exitCode、测试选择、任务结果、业务结果和清理。历史结果、可选检查和当前执行分别记录。沿用既有检查严格度与发布授权。
