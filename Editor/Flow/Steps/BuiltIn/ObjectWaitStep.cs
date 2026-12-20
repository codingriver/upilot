namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.object_wait", Subtitle = "等待场景对象状态", Description = "等待精确场景对象的条件满足，不重复执行操作。")]
    public sealed class ObjectWaitStep : FlowCapabilityStep { protected override string Kind => "object_wait"; }
}
