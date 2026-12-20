namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.editor_wait", Subtitle = "等待编辑器控件状态", Description = "持续观察编辑器条件直到匹配，不重复执行操作。",
        ArgumentsExample = "{\"windowType\":\"Project.Editor.ExampleWindow\",\"elementName\":\"save\",\"condition\":\"enabled\",\"expected\":true}")]
    public sealed class EditorWaitStep : EditorConditionStepBase
    {
        protected override bool WaitForMatch => true;
    }
}
