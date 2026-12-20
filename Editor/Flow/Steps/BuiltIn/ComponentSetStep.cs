namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.component_set", Subtitle = "设置组件属性", Description = "设置一个强类型序列化属性并验证回读，随后在 Finally 中显式恢复。")]
    public sealed class ComponentSetStep : FlowCapabilityStep { protected override string Kind => "component_set"; }
}
