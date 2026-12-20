namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.runtime_ui_wait", Subtitle = "等待运行时界面状态", Description = "在当前步骤原有截止时间内观察精确的运行时界面条件。")]
    public sealed class RuntimeUiWaitStep : RuntimeUiAutomationStep { protected override string Kind => "wait"; }
}
