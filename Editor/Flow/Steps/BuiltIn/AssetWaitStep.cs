namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.asset_wait", Subtitle = "等待资源状态", Description = "等待精确资源条件满足，保留资源 GUID 与本地文件身份，不刷新或导入资源。")]
    public sealed class AssetWaitStep : FlowCapabilityStep { protected override string Kind => "asset_wait"; }
}
