namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.runtime_ui_click", Subtitle = "点击运行时界面控件", Description = "派发一次绑定身份的运行时界面指针点击，不据此推断业务效果。")]
    public sealed class RuntimeUiClickStep : RuntimeUiAutomationStep { protected override string Kind => "click"; }
}
