namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.component_assert", Subtitle = "验证组件状态", Description = "验证精确组件的存在状态、启用状态或强类型序列化属性。")]
    public sealed class ComponentAssertStep : FlowCapabilityStep { protected override string Kind => "component_assert"; }
}
