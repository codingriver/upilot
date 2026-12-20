# 结果与报告

检查 FlowOutcomes、ReportWriter、ReportStream 和 Runner 投影，核对原始 Case、测试项验收和汇总。expectedErrorCodes 要覆盖主错误与附加错误，保留原始失败或超时。未核实框架资源释放、报告未完成、取消或执行器故障不能靠预期错误通过。

按[共享测试包](../../../../Tests~/UPilot.Tests/README.md)核对负向用例和剩余步骤跳过。验证导出字节范围、附件哈希和原 ID，分别报告业务清理、技术释放和证据状态。日志阈值不得裁剪报告。
