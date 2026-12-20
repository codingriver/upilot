namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.editor_menu_execute", Subtitle = "执行编辑器菜单命令", Description = "执行一次编辑器菜单操作；其业务效果需要另行断言。",
        ArgumentsExample = "{\"menuPath\":\"Window/General/Console\"}")]
    public sealed class EditorMenuExecuteStep : EditorActionStepBase
    {
        protected override string ActionKind => "menu";
    }
}
