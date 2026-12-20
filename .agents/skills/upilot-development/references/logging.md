# UPilot 项目日志分级

## 配置和生效时机

高级设置 → 维护 → 日志文件中的字段名为“日志级别”，保存到项目配置 `.upilot/config.json` 的 `outputs.logLevel`。字段下方说明每次 Flow 运行的 `flow.log` 只写入达到该运行级别的记录，新运行采用保存后的级别，进行中的运行沿用原级别。从低到高为 Debug、Info、Warning、Error、Exception，缺省 Info。Debug 表示执行细节，Info 表示主要节点，Warning 表示可继续的降级，Error 表示断言、超时、清理等已确认失败，Exception 表示失败路径的真实异常。保留原诊断语义，按各模块约定脱敏。通信正文仍须显式开启。

Unity 普通日志从保存成功后的下一条使用新值。Flow 在接纳时冻结级别并随原运行恢复；所有新入口、旧单次级别参数均以新运行接纳时的项目级别为准。预校验使用项目当前级别。异步工作保留原运行的归属与级别。Python Server 下次正常启动应用新值。高级设置仅保留一个项目级别编辑入口。原“详细运行日志”由 Debug 取代，对象 ID 及通信正文仍保留显式采集开关。

## 归属与输出流程

1. 业务 Step 可显式发布业务消息给订阅者，每次发布只调用每个已注册订阅一次。框架不自动存储、转发或打印。原生 Console 测试标记由原始生产者打印，现有采集器按原生类型采集。Step 成败、回执、业务输出以及 Flow 报告保持独立。
2. 框架日志按原生类别和严重度分级。文件仅写达到阈值的记录，普通 Console 同步控制 Debug、Info。达到阈值的 Warning 始终可见，真实 Error、Exception 始终报红，保留异常类型与堆栈。继续使用现有同根 10 秒聚合、终态和恢复结算策略；文件故障直接报红，不能回调同一文件写入器。
3. Flow 的 WriteFlowJournal 写结构化 flow.log，Step 正常节点为 Debug，Suite、Case 正常主要节点为 Info。WriteFlowVerbose 为 Debug 框架文本，写入普通 Logger。流水归属在过滤前更新，现有 Console 红色事件观察保留引用关系。UPilot 不自动把业务消息复制到流水或 Console。
4. 步骤返回失败、真实抛错、超时分别传递原错误码、原因、已有诊断与原始异常。由一个出口打印同一次故障。独立的执行、清理、采集现场失败分别保留。明确可降级的可选截图继续使用 Warning。普通取消沿用正常结果。

下表适用于 Unity 侧普通 UPilot 诊断。类别描述来源，例如 Flow、网络、插件；级别决定这条记录的输出。文件列表示通过级别筛选，实际写入沿用对应文件的配置。普通 Console 同步沿用该类别的现有输出规则。

| 单条日志的级别 | 允许写文件的项目设置 | 普通 Console 同步开启 | 普通 Console 同步关闭 |
| --- | --- | --- | --- |
| Debug | Debug | 达到阈值时显示 | 隐藏 |
| Info | Debug、Info | 达到阈值时显示 | 隐藏 |
| Warning | Debug、Info、Warning | 达到阈值时显示警告 | 达到阈值时显示警告 |
| Error | Debug、Info、Warning、Error | 红色显示 | 红色显示 |
| Exception | 全部五档 | 红色显示并保留异常信息 | 红色显示并保留异常信息 |

例如，设为 Exception 并关闭普通 Console 同步后，内置断言失败仍在 Console 报红，普通 Error 级的框架文件记录会被过滤，断言失败回执照常产生。若业务订阅者自行打印一条标记，Capture 仍可查询该条原生记录。

## Flow 反向测试

- 仅处理当前 Case 的 Normal 业务回调。Step 明确返回 Failed 和非空业务错误码，或用无内部异常的 FlowStepException 声明业务拒绝时，按冻结的 expectedErrorCodes 逐字、区分大小写匹配。命中即按 Info 输出一次“预期错误已命中”，含错误码、步骤实例和原因。沿用运行级别、文件与普通 Console 开关，过滤后也不补打。错码或未声明按原级别立即报红。
- JSON Step 的默认异常入口和执行器使用同一规则，前者已处理的同一异常沿用原标记去重。真实异常、包装的底层异常、超时、取消回调故障、Cleanup、Finally、资源未核实及框架故障不降级。业务回调返回的 `_TIMEOUT`、`_UNVERIFIED` 后缀与 `STEP_RESOURCE_` 前缀仍按技术故障处理。普通取消不变。业务原生 Console、订阅与 Capture 不改写。
- `flow.log` 保留失败 Step 和 Case 原始状态、错误码、堆栈和严重度。正常步骤及阶段切换不继承先前的 Case 错误，按 Debug 处理。归档匹配结论使用 `case.expected_failure_matched` 事件。Case 归档提交后，匹配成功的结论按 Info 输出“用例通过（符合预期）”，预期错误未出现时按 Error 输出 SUITE_EXPECTED_FAILURE_NOT_OBSERVED。其他已打印的故障不因归档重打。判定不依赖日志是否可见。
- 验收覆盖清理前已输出、错码、未出现、原始异常、后续清理失败、同一故障只输出一次、五档过滤及普通 Console 开关。核对原始流水、报告和最终判断。

## 复核要点

检查 Logger.Diagnostics、FlowLogPolicy、FlowUnityLogWriter、Server daily_logs 和 diagnostic_logs。JSON Step 已处理诊断后用同一个异常实例 MarkExceptionReported，包含按级别过滤的预期命中，未处理的交由执行器输出，记录过程中产生的独立错误另报。通信正文只在 Debug 且当前就绪 Bridge 明确开启时采集，跳过心跳。Python 普通输出使用 stderr 和按配置的文件，协议 stdout 保持可解析。

逐档检查普通 Console 开关、运行中修改设置、重载后原级别、一次原生标记、一次异常及聚合结算。用 test_project_log_levels.py 核对 Server 启动和 stderr，核实文件故障不会递归。
