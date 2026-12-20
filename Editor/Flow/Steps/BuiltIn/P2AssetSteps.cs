namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.asset_copy", Subtitle = "复制资源", Description = "通过共享 MCP 服务复制一个普通资源，并记录副本的自有身份。")]
    public sealed class AssetCopyStep : ThinResourceStep { protected override string Kind => "asset_copy"; }

    [FlowStep("upilot.asset_move", Subtitle = "移动资源", Description = "通过共享 MCP 服务移动一个普通资源，并验证 GUID 保持不变。")]
    public sealed class AssetMoveStep : ThinResourceStep { protected override string Kind => "asset_move"; }

    [FlowStep("upilot.asset_delete", Subtitle = "删除资源", Description = "删除精确身份对应的资源，或显式清理当前 Case 拥有的副本或空文件夹。")]
    public sealed class AssetDeleteStep : ThinResourceStep { protected override string Kind => "asset_delete"; }
}
