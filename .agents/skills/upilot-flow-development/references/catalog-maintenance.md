# 目录生成前先核对覆盖范围

对照生产 FlowStep 特性、目标工程实际编译的 unity_automation_tests_catalog、builtin-step-index 与 flow-focus-matrix。记录 Unity、包、宏和缺项来源。只有全量覆盖时才直接替换两个交付文件。按[维护流程](../../upilot-development/references/template-maintenance.md#built-in-steps-and-their-guides)用同一回执导出和 --check。

## 跨版本导出

使用同一源码修订的真实成功回执。单个 `--catalog` 不传 `--editor` 时仅供在临时目录查看该工程。维护分发双表时传入生产 `Editor` 目录，按需要重复 `--catalog`。导出器核对生产声明全集，拒绝单份回执重复、来源间同 ID 类型或展示信息及焦点契约冲突、未知 ID 和缺项。编译产生的 implementationRevision 不用于跨工程比较。

优先提供包含全部 Step 的回执组合。两个验收工程均未编译 [Unity 6.4 菜单程序集](../../../../Editor/Flow/MenuSteps/UPilot.Flow.Menu.Steps.Editor.asmdef) 时，可显式指定 `--baseline`，指向修改前已交付的两个 Markdown 文件的独立副本目录。基线两表 ID 必须相同且不得含源码外 ID。新增 ID 必须有真实编译回执。只保留本次所有回执都缺少的菜单行，保留的焦点行必须仍有一致的驱动契约。新增、改名或变更菜单行为时需提供相应真实目录，禁止借旧表推断。显示保留来源和 ID，区分编译可见和保留项。用同一份快照和回执生成并核对两个文件。

从仓库根运行如下命令，替换回执和快照路径。全量回执不需要 `--baseline`。先写临时输出，再检查差异并按模板流程更新分发源。

```powershell
$exporter = 'skills/upilot-flow/scripts/export_focus_matrix.py'
$inputs = @('--catalog', $catalog6, '--catalog', $catalog2022, '--editor', 'Editor', '--baseline', $snapshot)
foreach ($kind in 'focus', 'index') {
    $outFile = Join-Path $temporaryDirectory "$kind.md"
    python $exporter @inputs --kind $kind --output $outFile
    python $exporter @inputs --kind $kind --output $outFile --check
}
```

定向回归见 [目录测试](../../../../upilotserver~/tests/test_export_focus_matrix.py)。本工具仅生成声明，不代表目标工程已安装依赖或执行过对应 Step。
