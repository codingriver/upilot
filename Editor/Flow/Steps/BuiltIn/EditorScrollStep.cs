namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.editor_scroll", Subtitle = "滚动编辑器控件", Description = "向名称精确匹配的编辑器控件发送一次滚轮事件。",
        ArgumentsExample = "{\"windowType\":\"Project.Editor.ExampleWindow\",\"elementName\":\"items\",\"scrollDeltaY\":3}")]
    public sealed class EditorScrollStep : EditorActionStepBase, IFlowStepMetadataProvider
    {
        protected override string ActionKind => "scroll";
        public override FlowStepMetadata DescribeMetadata() => new()
        {
            allowedModes = new[] { "edit", "play", "pause" },
            requirements = new[] { "authoritativeEditor", "writeAccess" },
            resourceClaims = new[] { "editorInput" }, completionKind = "eventDispatch",
            recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"windowType\":{\"type\":\"string\"},\"windowTitle\":{\"type\":\"string\"},\"windowHandle\":{\"type\":\"string\"},\"elementName\":{\"type\":\"string\"},\"scrollDeltaX\":{\"type\":\"number\"},\"scrollDeltaY\":{\"type\":\"number\"},\"modifiers\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"windowType\",\"elementName\"],\"additionalProperties\":false}",
        };
    }
}
