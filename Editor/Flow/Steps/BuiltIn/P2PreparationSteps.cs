namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.object_duplicate", Subtitle = "复制场景对象", Description = "通过共享 MCP 服务复制一个精确场景对象，并记录新对象身份。")]
    public sealed class ObjectDuplicateStep : ThinResourceStep { protected override string Kind => "object_duplicate"; }

    [FlowStep("upilot.object_modify", Subtitle = "修改场景对象属性", Description = "通过共享 MCP 服务修改 name、tag、layer 或 isStatic，并验证回读结果。")]
    public sealed class ObjectModifyStep : ThinResourceStep { protected override string Kind => "object_modify"; }

    [FlowStep("upilot.prefab_create", Subtitle = "创建预制体", Description = "通过共享 MCP 服务将普通场景对象保存为新预制体。")]
    public sealed class PrefabCreateStep : ThinResourceStep { protected override string Kind => "prefab_create"; }

    [FlowStep("upilot.material_create", Subtitle = "创建材质", Description = "通过共享 MCP 服务创建一个材质，并记录其自有资源身份。")]
    public sealed class MaterialCreateStep : ThinResourceStep { protected override string Kind => "material_create"; }

    [FlowStep("upilot.material_assign", Subtitle = "设置对象材质", Description = "通过共享 MCP 服务将材质赋给已有 Renderer 槽位，并验证材质引用。")]
    public sealed class MaterialAssignStep : ThinResourceStep { protected override string Kind => "material_assign"; }
}
