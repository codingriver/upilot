namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.object_set_active", Subtitle = "设置场景对象激活状态", Description = "持久保存原始基线后设置一次 activeSelf，或在 Finally 中显式恢复该基线。")]
    public sealed class ObjectSetActiveStep : FlowCapabilityStep { protected override string Kind => "object_set_active"; }
}
