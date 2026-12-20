namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.runtime_ui_assert", Subtitle = "验证运行时界面状态", Description = "验证强类型的运行时界面观察状态或控件值，不修改控件。")]
    public sealed class RuntimeUiAssertStep : RuntimeUiAutomationStep { protected override string Kind => "assert"; }
}
