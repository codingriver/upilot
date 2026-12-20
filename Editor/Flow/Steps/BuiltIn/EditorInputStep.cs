namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.editor_input", Subtitle = "输入编辑器文本", Description = "向精确编辑器控件输入文本，整串策略仅支持 UI Toolkit TextField。keyboard 默认逐键输入，focus_set 写前聚焦一次，set 不请求焦点。整串赋值后核对结果。",
        ArgumentsExample = "{\"windowType\":\"Project.Editor.ExampleWindow\",\"elementName\":\"name\",\"text\":\"example\",\"mode\":\"replace\",\"strategy\":\"focus_set\"}")]
    public sealed class EditorInputStep : EditorActionStepBase
    {
        public override FlowStepMetadata DescribeMetadata() => new()
        {
            argumentEncoding = "json",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"windowType\":{\"type\":\"string\"},"
                + "\"windowTitle\":{\"type\":\"string\"},\"windowHandle\":{\"type\":\"string\"},"
                + "\"elementName\":{\"type\":\"string\"},\"text\":{\"type\":\"string\"},"
                + "\"mode\":{\"type\":\"string\",\"enum\":[\"replace\",\"append\"]}," + FlowTextStrategy.Schema
                + "},\"required\":[\"windowType\",\"elementName\",\"text\"],\"additionalProperties\":false}"
        };

        protected override string ActionKind => "input";
    }
}
