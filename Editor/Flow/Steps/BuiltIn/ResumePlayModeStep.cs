namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.resume_play_mode", Subtitle = "恢复运行模式", Description = "恢复已有 PlayMode 会话，并验证其实际状态。", ArgumentsExample = "{}")]
    public sealed class ResumePlayModeStep : PlayModePauseStepBase
    {
        protected override bool Pause => false;
    }
}
