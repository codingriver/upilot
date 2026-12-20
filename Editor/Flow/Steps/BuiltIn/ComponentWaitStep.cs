namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.component_wait", Subtitle = "等待组件状态", Description = "等待精确组件的存在状态、启用状态或强类型序列化属性满足条件，不重复执行操作。")]
    public sealed class ComponentWaitStep : FlowCapabilityStep { protected override string Kind => "component_wait"; }
}
