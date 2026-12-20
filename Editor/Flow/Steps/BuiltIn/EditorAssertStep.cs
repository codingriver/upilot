namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.editor_assert", Subtitle = "验证编辑器控件状态", Description = "立即验证观察到的编辑器窗口或控件条件。",
        ArgumentsExample = "{\"windowType\":\"Project.Editor.ExampleWindow\",\"elementName\":\"name\",\"condition\":\"value\",\"expected\":\"example\"}")]
    public sealed class EditorAssertStep : EditorConditionStepBase
    {
        protected override bool WaitForMatch => false;
    }
}
