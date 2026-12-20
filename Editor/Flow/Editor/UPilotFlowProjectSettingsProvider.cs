using System;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public static partial class UPilotFlowProjectSettingsProvider
    {
        private static bool _environment;
        private static readonly GUIContent PreStepDelayLabel = new("简写 YAML 步骤执行前延迟（ms）",
            "有界面运行简写 YAML 用例时，在步骤执行前等待指定的毫秒数。默认 0，不额外等待。");
        private static int Seconds(string label, int milliseconds, string tooltip)
        {
            double value = EditorGUILayout.DelayedDoubleField(new GUIContent(label + "（秒）", tooltip), milliseconds / 1000d);
            if (double.IsNaN(value) || double.IsInfinity(value) || value < 0.001 || value > int.MaxValue / 1000d)
            { EditorGUILayout.HelpBox("时间必须大于 0 且不超过 2147483 秒，无效值不保存。", MessageType.Error); return milliseconds; }
            return checked((int)Math.Round(value * 1000));
        }
        public static void DrawGui()
        {
            var settings = UPilotFlowProjectSettings.instance;
            EditorGUILayout.HelpBox("运行设置从下一次运行生效。输入 JSON 读取限制与当前 Step 显示设置即时生效。显式 Step / Case 配置优先。编译、Reload 和重连计入所在 Step 及 Case / Finally，期限不会重新计时。", MessageType.Info);
            EditorGUI.BeginChangeCheck();
            EditorGUILayout.LabelField("用例发现与准备", EditorStyles.boldLabel);
            string caseRoot = EditorGUILayout.DelayedTextField("用例根目录", settings.CaseRootDirectory);
            EditorGUILayout.LabelField("Assets 或已注册 UPM 包（Packages/<包名>）内的目录；选择包内目录时保存为 Packages/<包名>/…，其他位置不支持。修改后在 Runner 重新扫描。", EditorStyles.wordWrappedMiniLabel);
            int file = EditorGUILayout.Popup("JSON / YAML 准备", (int)settings.FilePreparation, new[] { "运行前完整准备", "用例执行前准备" });
            int csharp = EditorGUILayout.Popup("C# 准备", (int)settings.CSharpPreparation, new[] { "运行前全部生成", "用例执行前生成" });
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("参数与输出限制", EditorStyles.boldLabel);
            int length = EditorGUILayout.DelayedIntField("字符串默认最大长度（UTF-16）", settings.DefaultStringLength);
            int items = EditorGUILayout.DelayedIntField("数组默认最大元素数", settings.DefaultArrayItems);
            if (length < 1 || items < 1) EditorGUILayout.HelpBox("限制必须大于 0，无效值不保存。", MessageType.Error);
            int inputLength = EditorGUILayout.DelayedIntField(new GUIContent("输入 JSON 最大总长度", "UTF-16 长度，默认 16384；一个 Step 的输入，不是整个 Flow 文件。"), settings.InputJsonMaxLength);
            int inputDepth = EditorGUILayout.DelayedIntField(new GUIContent("输入 JSON 最大嵌套深度", "根对象算第 1 层，默认 16。"), settings.InputJsonMaxDepth);
            if (inputLength < 2 || inputDepth < 1) EditorGUILayout.HelpBox("输入 JSON 长度至少为 2、深度至少为 1。无效值不保存。", MessageType.Error);
            EditorGUILayout.LabelField("输入 JSON 限制从下一次读取起生效，包括当前运行；不重新校验已读输入。显式读取上限优先。", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Flow Runner 运行策略", EditorStyles.boldLabel);
            float previousLabelWidth = EditorGUIUtility.labelWidth;
            int delay;
            try
            {
                EditorGUIUtility.labelWidth = Mathf.Max(previousLabelWidth, EditorStyles.label.CalcSize(PreStepDelayLabel).x + 4f);
                delay = EditorGUILayout.DelayedIntField(PreStepDelayLabel, settings.PreStepDelayMs);
            }
            finally { EditorGUIUtility.labelWidth = previousLabelWidth; }
            bool continueCases = EditorGUILayout.ToggleLeft("用例失败后继续下一用例", settings.RunnerContinueOnCaseFailure);
            bool continueSteps = EditorGUILayout.ToggleLeft("Step 失败后继续后续步骤", settings.RunnerContinueOnStepFailure);
            bool debug = EditorGUILayout.ToggleLeft("失败时暂停调试", settings.RunnerDebugOnFailure);
            EditorGUILayout.LabelField("Runner 在点击运行时固定策略，覆盖来源中的运行策略；清理或安全故障始终停止。", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space();
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField("测试框架默认超时参数", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("先设置整批上限，再按准备、执行、失败处理与清理、报告的顺序配置。", EditorStyles.wordWrappedMiniLabel);
            var runtime = settings.RuntimeTimeouts;
            int batch = EditorGUILayout.DelayedIntField("整批总超时（分钟，1–1440）", settings.RunnerBatchTimeoutMinutes);
            EditorGUILayout.LabelField("整批包含准备、执行、暂停、清理和报告。超时不会延长 Step 或重新启动准备任务。", EditorStyles.wordWrappedMiniLabel);
            runtime.operationMs = Seconds("MCP Operation 默认总超时", runtime.operationMs, "默认 300 秒；未显式配置时取本值与完整计划预算的较大值，查询不续期。");
            int preparation = EditorGUILayout.DelayedIntField("内容准备与校验总超时（秒，1–600）", settings.RunnerPreparationTimeoutSeconds);
            EditorGUILayout.LabelField("内容准备包含主文件读取、依赖读取、C# 生成、参数校验和计划编译；同一用例或共享来源组共用预算，排队不重新分配额度。", EditorStyles.wordWrappedMiniLabel);
            int mode = Seconds("环境模式准备 Step 超时", settings.ModeTimeoutMs, "默认 180 秒；进入 EditMode / PlayMode，包含 Reload，并计入 Case Normal。目标模式已满足时直接完成。");
            int acquire = Seconds("共享夹具获取总超时", settings.FixtureAcquireMs, "默认 30 秒；共享组内窗口、输入设备和 UI 会话初始化共用，显式夹具预算优先。");
            runtime.recoveryMs = Seconds("检查点恢复读取超时", runtime.recoveryMs, "默认 60 秒；每次恢复读取固定额度，不延长原 Step/Case/整批期限。");
            bool automatic = EditorGUILayout.Popup("Case Normal 总超时", settings.AutomaticCaseTimeout ? 0 : 1, new[] { "根据计划自动计算", "使用固定默认值" }) == 0;
            runtime.caseDispatchMs = Seconds("Case 自动预算调度预留", runtime.caseDispatchMs, "默认 60 秒；用于计算 Normal 默认总预算，不是固定等待。");
            int normal;
            using (new EditorGUI.DisabledScope(automatic)) normal = Seconds("Case Normal 固定默认值", settings.CaseTimeoutMs, "仅 Normal 阶段；用例显式 caseTimeoutMs 优先。自动模式 = Normal 最坏路径（含环境准备和 Cleanup）+ 配置的调度预留；预留不是固定等待。");
            if (automatic) EditorGUILayout.LabelField("Normal 自动预算 = 最坏路径 + 上方调度预留（非固定等待）。", EditorStyles.wordWrappedMiniLabel);
            int step = Seconds("Step 执行默认超时", settings.StepTimeoutMs, "普通 Step 未显式指定时使用，默认 60 秒；包含该 Step 等待编译、Reload、重连的时间。Step 注册的专用超时优先。");
            DrawSpecialStepTimeouts(settings);
            runtime.snapshotWaitMs = Seconds("Snapshot 采集等待超时", runtime.snapshotWaitMs, "默认 3 秒；步骤参数优先，原生采集仍受 Step 剩余期限约束。");
            int cleanup = Seconds("Step Cleanup 默认超时", settings.CleanupTimeoutMs, "默认 10 秒，受所在阶段剩余总预算限制。");
            bool manual; int pause;
            using (new EditorGUI.DisabledScope(!debug))
            {
                manual = EditorGUILayout.Popup("暂停处理", settings.FailurePauseManual ? 1 : 0, new[] { "超时后软停止，进入 Finally", "等待手动处理（仍受总期限限制）" }) == 1;
                using (new EditorGUI.DisabledScope(manual)) pause = Seconds("失败暂停等待", settings.FailurePauseTimeoutMs, "默认 30 秒；暂停不会延长已固定的 Case / 整批期限。");
            }
            int final = Seconds("Finally 额外总超时", settings.FinallyTimeoutMs, "默认 120 秒；从退出 Normal 或原 Normal 期限起计一次。包括当前 Cancel/Cleanup、所有 Finally 和资源释放；到期硬停止。");
            int release = Seconds("共享夹具释放总超时", settings.FixtureReleaseMs, "默认 30 秒；共享组释放共用一次预算，不为每个 Case 重复分配。");
            runtime.stopReleaseMs = Seconds("硬停止技术资源释放上限", runtime.stopReleaseMs, "默认 10 秒；仅在原退出期限内尝试释放，Finally 到期后不额外加时，不恢复业务回调。");
            runtime.snapshotCancelMs = Seconds("Snapshot 取消释放宽限", runtime.snapshotCancelMs, "默认 2 秒；步骤参数优先，受清理/Finally 剩余期限约束。");
            runtime.consoleReadMs = Seconds("Console 证据读取超时", runtime.consoleReadMs, "默认 30 秒；读取阶段仍受所属报告/收尾剩余期限限制。");
            int report = Seconds("报告与证据汇总超时", settings.ReportTimeoutMs, "默认 15 秒；Case、Suite、Runner 批次报告各使用一次冻结预算，不包含业务清理。");
            runtime.historyReadMs = Seconds("历史结果读取超时", runtime.historyReadMs, "默认 60 秒；只读查询独立固定额度，不启动或恢复业务。");
            EditorGUILayout.LabelField("Server 外部监督沿用整批 / Suite 的原硬期限，不另分配超时。编译、连接和服务维护使用 UPilot 全局设置。", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.EndVertical();
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("日志与调试", EditorStyles.boldLabel);
            bool showCurrentStep = EditorGUILayout.ToggleLeft(
                new GUIContent("在 Game 视图中显示当前 Step", "在 PlayMode 的 Game 视图右上角显示当前套件、测试和步骤的标题与进度。默认开启，修改立即生效。"),
                settings.ShowCurrentStepInView);
            bool showTarget = EditorGUILayout.ToggleLeft(new GUIContent("显示操作目标", "在已定位的控件上显示可穿透输入的操作外框。"), settings.ShowOperationTarget);
            int targetHold;
            using (new EditorGUI.DisabledScope(!showTarget))
                targetHold = EditorGUILayout.DelayedIntField(new GUIContent("高亮停留时间（毫秒）", "从实际绘出的首帧开始计时，范围 0–5000。"), settings.TargetHoldMs);
            EditorGUILayout.LabelField("每次运行的 flow.log 按运行开始时的日志级别写入。可在高级设置 → 维护 → 日志文件中调整“日志级别”。", EditorStyles.wordWrappedMiniLabel);
            bool performanceDetails = EditorGUILayout.ToggleLeft("采集性能明细", settings.PerformanceDetails);
            EditorGUILayout.LabelField("默认关闭。只影响新运行；基本耗时和错误仍保留。", EditorStyles.wordWrappedMiniLabel);
            bool runnerJUnit = EditorGUILayout.ToggleLeft("本地 Flow Runner 生成 JUnit", settings.RunnerGenerateJUnit);
            bool runnerMarkdown = EditorGUILayout.ToggleLeft("本地 Flow Runner 自动生成 Markdown 报告", settings.RunnerGenerateMarkdown);
            EditorGUILayout.LabelField("默认关闭。开启后，每次运行结束时额外生成一份 report.md，包含整批结果。", EditorStyles.wordWrappedMiniLabel);
            bool host = settings.RequireOfficialHostByDefault, pointer = settings.RequireOfficialPointerDriverByDefault, keyboard = settings.RequireInputSystemKeyboardDriverByDefault;
            _environment = EditorGUILayout.Foldout(_environment, "环境要求", true);
            if (_environment)
            {
                host = EditorGUILayout.ToggleLeft("要求官方窗口宿主", host);
                pointer = EditorGUILayout.ToggleLeft("要求官方指针驱动", pointer);
                keyboard = EditorGUILayout.ToggleLeft("要求 Input System 键盘驱动", keyboard);
                EditorGUILayout.LabelField("这些项目要求不能被单次运行放宽。", EditorStyles.wordWrappedMiniLabel);
            }
            if (EditorGUI.EndChangeCheck())
            {
                if (length > 0) settings.DefaultStringLength = length;
                if (items > 0) settings.DefaultArrayItems = items;
                if (inputLength >= 2) settings.InputJsonMaxLength = inputLength;
                if (inputDepth >= 1) settings.InputJsonMaxDepth = inputDepth;
                settings.RuntimeTimeouts = runtime;
                settings.CaseRootDirectory = caseRoot; settings.FilePreparation = (FlowPreparationTiming)file; settings.CSharpPreparation = (FlowPreparationTiming)csharp;
                settings.RunnerPreparationTimeoutSeconds = preparation; settings.RunnerBatchTimeoutMinutes = batch;
                settings.StepTimeoutMs = step; settings.CleanupTimeoutMs = cleanup; settings.AutomaticCaseTimeout = automatic;
                settings.FixtureAcquireMs = acquire; settings.FixtureReleaseMs = release;
                settings.CaseTimeoutMs = normal; settings.FinallyTimeoutMs = final; settings.ModeTimeoutMs = mode; settings.ReportTimeoutMs = report;
                settings.RunnerContinueOnCaseFailure = continueCases; settings.RunnerContinueOnStepFailure = continueSteps; settings.RunnerDebugOnFailure = debug;
                settings.FailurePauseManual = manual; settings.FailurePauseTimeoutMs = pause;
                settings.PerformanceDetails = performanceDetails; settings.PreStepDelayMs = delay; settings.RunnerGenerateJUnit = runnerJUnit;
                settings.RunnerGenerateMarkdown = runnerMarkdown;
                settings.ShowCurrentStepInView = showCurrentStep;
                settings.ShowOperationTarget = showTarget;
                settings.TargetHoldMs = targetHold;
                settings.RequireOfficialHostByDefault = host; settings.RequireOfficialPointerDriverByDefault = pointer; settings.RequireInputSystemKeyboardDriverByDefault = keyboard;
                settings.SaveSettings();
            }
            EditorGUILayout.Space();
            if (GUILayout.Button("恢复 Flow 默认设置")) { settings.ResetDefaults(); settings.SaveSettings(); }
            EditorGUILayout.LabelField("修改自动保存；恢复默认包含本页全部项目设置。", EditorStyles.wordWrappedMiniLabel);
        }
    }
}
