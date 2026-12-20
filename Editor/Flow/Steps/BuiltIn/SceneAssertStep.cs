namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.scene_assert", Subtitle = "验证场景状态", Description = "验证精确场景的实际观察状态，不打开或保存场景。")]
    public sealed class SceneAssertStep : FlowCapabilityStep { protected override string Kind => "scene_assert"; }
}
