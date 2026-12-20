namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.runtime_ui_input", Subtitle = "输入运行时界面文本", Description = "在运行时 uGUI、TMP 或 UI Toolkit 输入文本。keyboard 默认逐键输入，focus_set 写前聚焦一次，set 不请求焦点。整串赋值后核对结果。")]
    public sealed class RuntimeUiInputStep : RuntimeUiAutomationStep { protected override string Kind => "input"; }
}
