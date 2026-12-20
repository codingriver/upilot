# Flow 来源与业务验收

## 共享来源检查

共享测试包的 Flow 来源、步骤组或引用变更后，从仓库根执行只读检查。使用装有 PyYAML 的 Python 环境，例如仓库的 Server 开发环境。

```text
python .agents/skills/upilot-acceptance/scripts/check_flow_sources.py
```

[检查脚本](../scripts/check_flow_sources.py)遍历 `Tests~/UPilot.Tests/Tests/Flow` 下的 JSON 和 YAML，逐层检查重复键、语法、共享包步骤组路径及示例数据文件。失败时记录文件路径和原因。迁移还需查找旧路径和标识的调用方、文档、测试以及派生 Job。涉及 UI 套件时执行 `python Tests~/UPilot.Tests/Tests/Flow/Jobs/build_ui_jobs.py --check`。

## 在 Runner 核对来源

1. 按[项目选择](project-identity.md)确认实际工程。记录来源变更前的路径、分组和测试项，以及当前扫描目录、类型和筛选条件。共享来源根为 `Packages/io.github.codingriver.upilot.tests/Tests/Flow`。保留用户设置和旧缓存现场。
2. 来源清单或发现逻辑变更时，走真实 **UPilot → Flow Runner → 扫描用例** 流程，完成后再执行 **刷新**。核对重开后的清单。仅改已有文件内容时可刷新已知来源。扫描停止、范围不完整、沿用旧快照或读取失败时，记录具体问题及受影响范围。缓存行为见 [Runner 契约](../../upilot-flow-development/references/runner.md)。
3. 对照当前目录和已启用类型检查来源增删、读取诊断、分组、层级、测试项数量及身份。确认新增项可选、旧路径和失效选择已移除。检查显示时注意搜索、层级筛选及隐藏的高亮项。区分文件来源数、Case 数与测试项数。只调用后台扫描方法时标明验证范围，窗口按钮和可见结果需有实际界面证据。
4. 用 `unity_flow_validate` 校验受影响的计划，包括引用已改步骤组的上层计划。核对 `ok`、诊断、`executionSupported` 和版本或依赖限制。按范围记录静态检查、Runner 发现、界面操作、计划校验和实际执行结果。只要求检查或校验时到此结束。

## 定向业务执行

清单检查覆盖整个来源目录。业务执行限于任务范围内的测试项和直接回归。

使用[共享测试包](../../../../Tests~/UPilot.Tests/README.md)的原生 Case 和 Suite。按来源及 selectionId 冻结测试项，核对真实目录能力。先验证完整计划，单次启动后跟踪原 operationId、runId、Case 和 occurrence。动态绑定保留到运行期判定。

核查独立业务接收器、预期错误码集合、Finally 跳过项、技术释放、报告和附件。超时或取消后检查迟到输入。强焦点项串行，不夹带其他窗口操作。用例对应的 CI Job 与共享构建器一起检查。
