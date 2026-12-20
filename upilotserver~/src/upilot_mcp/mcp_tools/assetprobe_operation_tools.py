"""Typed AssetProbe previews. A single apply consumes the owner-frozen operation plan."""
from __future__ import annotations

from typing import Annotated, Any

from pydantic import BeforeValidator, Field, JsonValue, WithJsonSchema

from .. import mcp_stdio_server as runtime
from ..assetprobe_contract import OperationIdentity, inline_model_schema
from ..asset_operation_contract import (AssetGuid, AssetPath, AssetPathMapping, OPERATION_MODELS,
    ReferenceMapping, AnimationCurveTarget, SelectableTarget, TilemapTarget)
from ..tool_registry import register_public_tool

PathMapping = Annotated[dict[str, Any],
    BeforeValidator(lambda value: AssetPathMapping.model_validate(value).model_dump()),
    WithJsonSchema(AssetPathMapping.model_json_schema())]
Mappings = Annotated[list[PathMapping], Field(min_length=1, max_length=20000)]
AssetGuids = Annotated[list[AssetGuid], Field(min_length=1, max_length=20000)]
RegisteredParameters = Annotated[dict[str, JsonValue], WithJsonSchema({"type": "object", "additionalProperties": {}})]


def _input(model):
    return Annotated[dict[str, Any], BeforeValidator(lambda value: model.model_validate(value).model_dump()),
        WithJsonSchema(inline_model_schema(model))]


MappingInput = _input(ReferenceMapping)
VerificationInput = _input(OPERATION_MODELS["asset_verify"])
CurveInput = _input(AnimationCurveTarget)
SelectableInput = _input(SelectableTarget)
TilemapInput = _input(TilemapTarget)
ReferenceMappings = Annotated[list[MappingInput], Field(min_length=1, max_length=20000)]


@runtime.mcp.tool(description="对明确Assets范围启动只读验证：subassets列出资产/子资源身份；sprite_replacement检查支持的Prefab Sprite字段中旧引用已消失且新引用存在。返回当次任务，使用operation_status/results观察；不生成执行计划、不调用apply、不保存资产，失败不重试。")
async def unity_assetprobe_asset_verify(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: VerificationInput):
    return await _call("unity_assetprobe_asset_verify", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


@runtime.mcp.tool(description="预览独立Assets/*.anim中明确object-reference curve的Sprite映射。binding的path/typeName/propertyName精确匹配现有曲线元数据，typeName不是执行入口；保持关键帧时间，原值映射一次不级联。执行用operation_apply。")
async def unity_assetprobe_animation_sprite_replace_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        curves: Annotated[list[CurveInput], Field(min_length=1, max_length=20000)], mappings: ReferenceMappings):
    return await _call("unity_assetprobe_animation_sprite_replace_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, curves=curves, mappings=mappings)


@runtime.mcp.tool(description="预览明确Prefab持久Selectable组件GlobalObjectId及指定SpriteState字段的Sprite映射，仅选定states参与。原值映射一次，不修改其他状态或创建隐式override；执行用operation_apply。")
async def unity_assetprobe_selectable_sprite_replace_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        targets: Annotated[list[SelectableInput], Field(min_length=1, max_length=20000)], mappings: ReferenceMappings):
    return await _call("unity_assetprobe_selectable_sprite_replace_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, targets=targets, mappings=mappings)


@runtime.mcp.tool(description="预览已保存Scene中明确Tilemap组件GlobalObjectId、cell坐标与TileBase引用映射。修改场景内存并保留原生Undo，不修改共享Tile资产、不自动保存场景；原值一次映射。执行用operation_apply。")
async def unity_assetprobe_tilemap_replace_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        targets: Annotated[list[TilemapInput], Field(min_length=1, max_length=20000)], mappings: ReferenceMappings):
    return await _call("unity_assetprobe_tilemap_replace_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, targets=targets, mappings=mappings)


async def _call(name, args, **facade_args):
    runtime._log_tool_call(name, args)
    result = await getattr(runtime._get_facade(), name.removeprefix("unity_"))(**facade_args)
    return runtime._log_tool_result(name, runtime._payload(result))


@runtime.mcp.tool(description="预览注册模板创建资产。仅接受目录中的templateId/version及其schema参数，明确Assets目标路径，冲突报错。预览不创建资产；执行使用operation_apply。失败不自动删除已创建产物。")
async def unity_assetprobe_asset_create_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        templateId: OperationIdentity, templateVersion: OperationIdentity, assetPath: AssetPath,
        parameters: RegisteredParameters | None = None):
    return await _call("unity_assetprobe_asset_create_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, template_id=templateId,
        template_version=templateVersion, asset_path=assetPath, parameters=parameters)


@runtime.mcp.tool(description="预览明确GUID到目标路径的资源复制；目录成员在预览冻结，目标必须不存在，副本使用新GUID，禁止复制meta制造重复身份。执行使用operation_apply；首错停止，无重试或失败补偿。")
async def unity_assetprobe_asset_copy_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity, mappings: Mappings):
    return await _call("unity_assetprobe_asset_copy_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, mappings=mappings)


@runtime.mcp.tool(description="预览明确GUID到目标路径的资源移动或重命名。保持GUID，目录成员与必要临时路径在预览冻结，目标冲突报错。执行使用operation_apply；失败保留已移动状态，不自动移回。")
async def unity_assetprobe_asset_move_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity, mappings: Mappings):
    return await _call("unity_assetprobe_asset_move_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, mappings=mappings)


@runtime.mcp.tool(description="预览明确资产GUID的删除及目录成员，展示反向依赖与动态/字符串引用覆盖缺口；已知外部引用阻止删除。执行使用operation_apply；无备份、恢复、失败重试，不提供无边界未使用资源清理。")
async def unity_assetprobe_asset_delete_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity, assetGuids: AssetGuids):
    return await _call("unity_assetprobe_asset_delete_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, asset_guids=assetGuids)


@runtime.mcp.tool(description="对明确资产GUID的Reimport做参数和前置预检，不声称完整预览导入回调产物。operation_apply只派发一次，按原预算观察权威导入/编译事实；失败不再次导入、不补查或恢复。")
async def unity_assetprobe_asset_reimport_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity, assetGuids: AssetGuids):
    return await _call("unity_assetprobe_asset_reimport_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, asset_guids=assetGuids)


@runtime.mcp.tool(description="预检明确SpriteAtlas GUID及显式Unity BuildTarget的图集打包。无完整产物差异时标为preflight；operation_apply消费计划并执行一次，不自动切平台或重试。")
async def unity_assetprobe_atlas_pack_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
                                            atlasGuids: AssetGuids, buildTarget: OperationIdentity):
    return await _call("unity_assetprobe_atlas_pack_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, atlas_guids=atlasGuids, build_target=buildTarget)


@runtime.mcp.tool(description="预检明确注册的项目动作actionId/version及其schema参数。未注册动作拒绝；不接受任意代码、方法名或MenuItem扫描。无dry-run时仅前置预检，operation_apply执行一次；未知结果不可重放。")
async def unity_assetprobe_project_action_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        actionId: OperationIdentity, actionVersion: OperationIdentity, parameters: RegisteredParameters | None = None):
    return await _call("unity_assetprobe_project_action_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, action_id=actionId,
        action_version=actionVersion, parameters=parameters)


@runtime.mcp.tool(description="消费当前domain内的通用AssetProbe计划planId/token一次；操作类型、版本、目标和参数由预览冻结，提交不可改变。首错停止，可能已有部分修改；禁止自动重试、补查、回滚或继续剩余项，由用户处理后重新开始。Sprite专用计划继续使用sprite_replace_apply。")
async def unity_assetprobe_operation_apply(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
                                         planId: OperationIdentity, token: OperationIdentity):
    return await _call("unity_assetprobe_operation_apply", {"requestId": requestId,
        "expectedServerLifecycleId": expectedServerLifecycleId, "planId": planId}, request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, plan_id=planId, token=token)


for _suffix in ("asset_verify", "asset_create_preview", "asset_copy_preview", "asset_move_preview", "asset_delete_preview",
                "asset_reimport_preview", "atlas_pack_preview", "project_action_preview", "operation_apply",
                "animation_sprite_replace_preview", "selectable_sprite_replace_preview", "tilemap_replace_preview"):
    _name = "unity_assetprobe_" + _suffix
    _writes = _suffix == "operation_apply"
    register_public_tool(_name, public_handler=globals()[_name], category="assetprobe", idempotent=False,
        destructive=_writes, requires_write_access=_writes, play_mode_policy="blocked", required_editor_mode="edit",
        feature="assetprobe", capability_requirements=("assetProbe.protocolVersion=1",))


PrefabFieldsInput = _input(OPERATION_MODELS["prefab_fields"])


@runtime.mcp.tool(description="预览Prefab对象的显式字段掩码修改。仅setX=true的字段参与；重名冲突报错，不自动改名。明确componentType限定Behaviour；不保存用户打开的编辑文档。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_prefab_fields_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: PrefabFieldsInput):
    return await _call("unity_assetprobe_prefab_fields_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


ColliderTriggerInput = _input(OPERATION_MODELS["collider_trigger_off"])


@runtime.mcp.tool(description="预览Assets范围内Collider isTrigger关闭；保持其他物理字段，显式选择需重新生成计划。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_collider_trigger_off_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: ColliderTriggerInput):
    return await _call("unity_assetprobe_collider_trigger_off_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


ReferenceReplaceInput = _input(OPERATION_MODELS["reference_replace"])


@runtime.mcp.tool(description="预览已支持sprite/material/texture/font/tmp_font字段适配器的精确GUID/fileId多映射；原值映射一次不级联，未知字段适配器拒绝。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_reference_replace_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: ReferenceReplaceInput):
    return await _call("unity_assetprobe_reference_replace_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


PrefabOverrideInput = _input(OPERATION_MODELS["prefab_override"])


@runtime.mcp.tool(description="预览明确Prefab属性override的apply或revert，列出实际来源文件和影响；不执行ApplyAll/RevertAll，不越过指定写范围。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_prefab_override_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: PrefabOverrideInput):
    return await _call("unity_assetprobe_prefab_override_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


MissingReferenceInput = _input(OPERATION_MODELS["missing_reference"])


@runtime.mcp.tool(description="预览明确组件GlobalObjectId/属性路径到资产身份的缺失引用修复。普通null只能按显式字段赋值，不猜测缺失身份，不改m_Script。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_missing_reference_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: MissingReferenceInput):
    return await _call("unity_assetprobe_missing_reference_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


MissingScriptInput = _input(OPERATION_MODELS["missing_script"])


@runtime.mcp.tool(description="预览明确Prefab对象的Missing Script槽位移除及序列化数据损失；不冒充脚本重新绑定，不备份或补偿。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_missing_script_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: MissingScriptInput):
    return await _call("unity_assetprobe_missing_script_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


SceneFieldsInput = _input(OPERATION_MODELS["scene_fields"])


@runtime.mcp.tool(description="预览已保存场景明确GameObject或Component GlobalObjectId的字段掩码修改。仅修改内存、保留原生Undo与dirty，不自动保存场景。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_scene_fields_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: SceneFieldsInput):
    return await _call("unity_assetprobe_scene_fields_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


SceneSaveInput = _input(OPERATION_MODELS["scene_save"])

SceneReferenceReplaceInput = _input(OPERATION_MODELS["scene_reference_replace"])


@runtime.mcp.tool(description="预览已保存且已加载Scene内明确GameObject/Component GlobalObjectId的引用多映射。GameObject只取自身组件，不展开子树；仅支持sprite/material/texture/font/tmp_font适配器，可限定propertyPaths。按原值映射一次，保留Undo与实例override，只改内存不保存；执行用operation_apply，保存另用scene_save。")
async def unity_assetprobe_scene_reference_replace_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: SceneReferenceReplaceInput):
    return await _call("unity_assetprobe_scene_reference_replace_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


@runtime.mcp.tool(description="独立预览保存明确scenePaths中的已打开且已保存场景；冻结当前dirty及场景内容，不创建新场景路径、不保存其他脏场景。执行用operation_apply，首错停止，无自动重试或恢复。")
async def unity_assetprobe_scene_save_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: SceneSaveInput):
    return await _call("unity_assetprobe_scene_save_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


ComponentEditInput = _input(OPERATION_MODELS["component_edit"])


@runtime.mcp.tool(description="预览明确组件类型的add/remove；scope分Prefab或Scene，隐式RequireComponent依赖、重复限制或被引用关系阻止操作。Scene内存修改不自动保存。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_component_edit_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: ComponentEditInput):
    return await _call("unity_assetprobe_component_edit_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


TextureImporterInput = _input(OPERATION_MODELS["texture_importer"])


@runtime.mcp.tool(description="预览TextureImporter显式字段掩码与指定平台覆盖；不改未选择字段/平台，不重切Sprite。执行一次重导入并正常验证，失败不重试。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_texture_importer_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: TextureImporterInput):
    return await _call("unity_assetprobe_texture_importer_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


TexturePlatformClearInput = _input(OPERATION_MODELS["texture_platform_clear"])


@runtime.mcp.tool(description="预览清除明确TextureImporter平台覆盖的独立操作；保留其他平台覆盖，不将清除混同一般字段修改。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_texture_platform_clear_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: TexturePlatformClearInput):
    return await _call("unity_assetprobe_texture_platform_clear_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


ModelImporterInput = _input(OPERATION_MODELS["model_importer"])


@runtime.mcp.tool(description="预览ModelImporter的isReadable/materialImportMode/importAnimation显式字段掩码；不修改Avatar、动画切片等未声明字段。 执行使用operation_apply消费当前计划，首错停止，无自动重试、补查或恢复。")
async def unity_assetprobe_model_importer_preview(requestId: OperationIdentity, expectedServerLifecycleId: OperationIdentity,
        parameters: ModelImporterInput):
    return await _call("unity_assetprobe_model_importer_preview", locals(), request_id=requestId,
        expected_server_lifecycle_id=expectedServerLifecycleId, parameters=parameters)


for _family in ("prefab_fields", "collider_trigger_off", "reference_replace", "prefab_override", "missing_reference", "missing_script", "scene_fields", "scene_reference_replace", "scene_save", "component_edit", "texture_importer", "texture_platform_clear", "model_importer"):
    _name = "unity_assetprobe_" + _family + "_preview"
    register_public_tool(_name, public_handler=globals()[_name], category="assetprobe", idempotent=False,
        destructive=False, requires_write_access=False, play_mode_policy="blocked", required_editor_mode="edit",
        feature="assetprobe", capability_requirements=("assetProbe.protocolVersion=1",))
