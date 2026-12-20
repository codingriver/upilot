namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.asset_assert", Subtitle = "验证资源状态", Description = "验证资源的精确身份、类型或强类型序列化数据，不刷新或导入资源。")]
    public sealed class AssetAssertStep : FlowCapabilityStep { protected override string Kind => "asset_assert"; }
}
