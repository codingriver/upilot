namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.object_assert", Subtitle = "验证场景对象状态", Description = "验证精确场景对象的实际观察状态。")]
    public sealed class ObjectAssertStep : FlowCapabilityStep { protected override string Kind => "object_assert"; }
}
