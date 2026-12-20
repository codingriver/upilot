namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.editor_keypress", Subtitle = "发送编辑器按键", Description = "验证系统、窗口和控件焦点后，在有界恢复预算内向精确接收方发送 Unity 按键事件；不注入系统键盘输入。",
        ArgumentsExample = "{\"windowType\":\"Project.Editor.ExampleWindow\",\"elementName\":\"input\",\"keyCode\":\"Return\"}")]
    public sealed class EditorKeypressStep : EditorActionStepBase, IFlowStepMetadataProvider
    {
        protected override string ActionKind => "keypress";
        public override FlowStepMetadata DescribeMetadata() => new()
        {
            allowedModes = new[] { "edit", "play", "pause" },
            requirements = new[] { "authoritativeEditor", "writeAccess" },
            resourceClaims = new[] { "editorInput" }, completionKind = "eventDispatch",
            recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"windowType\":{\"type\":\"string\"},\"windowTitle\":{\"type\":\"string\"},\"windowHandle\":{\"type\":\"string\"},\"elementName\":{\"type\":\"string\",\"minLength\":1},\"keyCode\":{\"type\":\"string\"},\"modifiers\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}},\"required\":[\"windowType\",\"keyCode\"],\"additionalProperties\":false}",
        };
    }
}
