namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.editor_click", Subtitle = "点击编辑器控件", Description = "点击精确编辑器窗口中名称唯一的控件。",
        ArgumentsExample = "{\"windowType\":\"Project.Editor.ExampleWindow\",\"elementName\":\"save\"}")]
    public sealed class EditorClickStep : EditorActionStepBase
    {
        protected override string ActionKind => "click";
    }
}
