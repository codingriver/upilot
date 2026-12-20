namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.pause_play_mode", Subtitle = "暂停运行模式", Description = "暂停已有 PlayMode 会话，并验证其实际状态。", ArgumentsExample = "{}")]
    public sealed class PausePlayModeStep : PlayModePauseStepBase
    {
        protected override bool Pause => true;
    }
}
