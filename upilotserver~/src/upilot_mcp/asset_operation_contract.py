"""Typed inputs for registered AssetProbe operations; Unity owns plans and execution."""
from __future__ import annotations

import json
from typing import Annotated, Literal

from pydantic import AfterValidator, Field, JsonValue, StrictBool, StrictInt, StrictStr, model_validator

from .assetprobe_contract import StrictModel, OperationIdentity, SpriteAssetReference, project_path

AssetGuid = Annotated[StrictStr, Field(pattern=r"^[0-9a-fA-F]{32}$")]


def _asset_path(value: str) -> str:
    if not project_path(value) or not value.startswith("Assets/"):
        raise ValueError("Supply a normalized path beneath Assets.")
    return value


AssetPath = Annotated[StrictStr, Field(pattern=r"^Assets/[^\\:\x00]+$"), AfterValidator(_asset_path)]


class AssetPathMapping(StrictModel):
    sourceGuid: AssetGuid
    targetPath: AssetPath


class AssetTransferParameters(StrictModel):
    mappings: list[AssetPathMapping] = Field(min_length=1, max_length=20000)


class AssetTargetsParameters(StrictModel):
    assetGuids: list[AssetGuid] = Field(min_length=1, max_length=20000)


class AtlasPackParameters(StrictModel):
    atlasGuids: list[AssetGuid] = Field(min_length=1, max_length=20000)
    buildTarget: OperationIdentity


class AssetCreateParameters(StrictModel):
    templateId: OperationIdentity
    templateVersion: OperationIdentity
    assetPath: AssetPath
    parameters: dict[str, JsonValue] = Field(default_factory=dict)


class ProjectActionParameters(StrictModel):
    actionId: OperationIdentity
    actionVersion: OperationIdentity
    parameters: dict[str, JsonValue] = Field(default_factory=dict)


class ReferenceMapping(StrictModel):
    source: SpriteAssetReference
    target: SpriteAssetReference


class AnimationCurveTarget(StrictModel):
    assetPath: AssetPath
    path: StrictStr
    typeName: OperationIdentity
    propertyName: OperationIdentity

    @model_validator(mode="after")
    def standalone_clip(self):
        if not self.assetPath.lower().endswith(".anim"):
            raise ValueError("Only standalone Assets/*.anim clips are supported.")
        return self


class SelectableTarget(StrictModel):
    assetPath: AssetPath
    objectId: OperationIdentity
    states: list[Literal["highlightedSprite", "pressedSprite", "selectedSprite", "disabledSprite"]] = Field(min_length=1)

    @model_validator(mode="after")
    def unique_states(self):
        if len(set(self.states)) != len(self.states):
            raise ValueError("Duplicate SpriteState entries are not permitted.")
        return self


class TileCell(StrictModel):
    x: StrictInt = Field(ge=-(2**31), le=2**31-1)
    y: StrictInt = Field(ge=-(2**31), le=2**31-1)
    z: StrictInt = Field(ge=-(2**31), le=2**31-1)


class TilemapTarget(StrictModel):
    objectId: OperationIdentity
    cells: list[TileCell] = Field(min_length=1, max_length=20000)

    @model_validator(mode="after")
    def unique_cells(self):
        if len({(cell.x, cell.y, cell.z) for cell in self.cells}) != len(self.cells):
            raise ValueError("Duplicate Tilemap cells are not permitted.")
        return self


class MappedOperationParameters(StrictModel):
    mappings: list[ReferenceMapping] = Field(min_length=1, max_length=20000)

    @model_validator(mode="after")
    def unique_sources(self):
        identities = {(value.source.guid.lower(), int(value.source.localFileId)) for value in self.mappings}
        if len(identities) != len(self.mappings):
            raise ValueError("Each original reference identity may occur only once; mappings do not cascade.")
        return self


class AnimationSpriteParameters(MappedOperationParameters):
    curves: list[AnimationCurveTarget] = Field(min_length=1, max_length=20000)

    @model_validator(mode="after")
    def unique_bindings(self):
        if len({(c.assetPath, c.path, c.typeName, c.propertyName) for c in self.curves}) != len(self.curves):
            raise ValueError("Duplicate animation curve bindings are not permitted.")
        return self


class SelectableSpriteParameters(MappedOperationParameters):
    targets: list[SelectableTarget] = Field(min_length=1, max_length=20000)

    @model_validator(mode="after")
    def unique_targets(self):
        if len({target.objectId for target in self.targets}) != len(self.targets):
            raise ValueError("Duplicate Selectable targets are not permitted.")
        return self


class TilemapParameters(MappedOperationParameters):
    targets: list[TilemapTarget] = Field(min_length=1, max_length=20000)

    @model_validator(mode="after")
    def unique_targets(self):
        if len({target.objectId for target in self.targets}) != len(self.targets):
            raise ValueError("Duplicate Tilemap targets are not permitted.")
        if sum(len(target.cells) for target in self.targets) > 20000:
            raise ValueError("At most 20000 Tilemap cells per operation.")
        return self


def _scope_path(value: str) -> str:
    if not project_path(value) or value.split("/")[0] != "Assets":
        raise ValueError("Supply normalized Assets paths.")
    return value


ScopePath = Annotated[StrictStr, AfterValidator(_scope_path)]


class AssetVerificationParameters(StrictModel):
    paths: list[ScopePath] = Field(min_length=1, max_length=20000)
    recursive: StrictBool = True
    mode: Literal["subassets", "sprite_replacement"] = "subassets"
    source: SpriteAssetReference | None = None
    target: SpriteAssetReference | None = None

    @model_validator(mode="after")
    def sprite_references(self):
        if self.mode == "sprite_replacement":
            if self.source is None or self.target is None:
                raise ValueError("Sprite verification requires explicit source and target references.")
            if (self.source.guid.lower(), int(self.source.localFileId)) == (self.target.guid.lower(), int(self.target.localFileId)):
                raise ValueError("Sprite verification requires distinct source and target references.")
        return self


class EditingScope(StrictModel):
    paths: list[ScopePath] = Field(min_length=1, max_length=20000)
    recursive: StrictBool = True
    includeInactive: StrictBool = True
    selectedItemIds: list[OperationIdentity] | None = None


class ObjectFieldChanges(StrictModel):
    setName: StrictBool = False
    name: StrictStr = ""
    setTag: StrictBool = False
    tag: StrictStr = ""
    setLayer: StrictBool = False
    layer: StrictInt = Field(default=0, ge=0, le=31)
    setActive: StrictBool = False
    active: StrictBool = True
    setBehaviourEnabled: StrictBool = False
    behaviourEnabled: StrictBool = True

    @model_validator(mode="after")
    def required_changed_values(self):
        if self.setName and not self.name.strip() or self.setTag and not self.tag.strip():
            raise ValueError("Explicit name/tag changes require a nonblank value.")
        return self


class PrefabFieldsParameters(EditingScope):
    changes: ObjectFieldChanges = Field(default_factory=ObjectFieldChanges)
    componentType: StrictStr = ""


class AssetFieldTarget(StrictModel):
    assetPath: AssetPath
    objectId: OperationIdentity
    propertyPath: OperationIdentity


class ColliderTriggerField(AssetFieldTarget):
    propertyPath: Literal["m_IsTrigger"]


class ColliderTriggerOffParameters(EditingScope):
    fields: list[ColliderTriggerField] | None = None


class ReferenceReplaceParameters(EditingScope, MappedOperationParameters):
    fieldAdapter: Literal["sprite", "material", "texture", "font", "tmp_font"] = "sprite"
    fields: list[AssetFieldTarget] | None = None


class PrefabOverrideParameters(EditingScope):
    action: Literal["apply", "revert"]
    fields: list[AssetFieldTarget] = Field(min_length=1, max_length=20000)


class MissingReferenceAssignment(AssetFieldTarget):
    target: SpriteAssetReference


class MissingReferenceParameters(EditingScope):
    assignments: list[MissingReferenceAssignment] = Field(min_length=1, max_length=20000)


class AssetObjectTarget(StrictModel):
    assetPath: AssetPath
    objectId: OperationIdentity


class MissingScriptParameters(EditingScope):
    targets: list[AssetObjectTarget] = Field(min_length=1, max_length=20000)


class SceneFieldsParameters(StrictModel):
    objectIds: list[OperationIdentity] = Field(min_length=1, max_length=20000)
    changes: ObjectFieldChanges = Field(default_factory=ObjectFieldChanges)
    componentType: StrictStr = ""


class SceneReferenceReplaceParameters(MappedOperationParameters):
    objectIds: list[OperationIdentity] = Field(min_length=1, max_length=20000)
    fieldAdapter: Literal["sprite", "material", "texture", "font", "tmp_font"] = "sprite"
    propertyPaths: list[OperationIdentity] | None = None

    @model_validator(mode="after")
    def unique_targets_and_fields(self):
        if len(set(self.objectIds)) != len(self.objectIds):
            raise ValueError("Duplicate Scene target identities are not permitted.")
        if self.propertyPaths is not None and len(set(self.propertyPaths)) != len(self.propertyPaths):
            raise ValueError("Duplicate Scene property paths are not permitted.")
        return self


class SceneSaveParameters(StrictModel):
    scenePaths: list[AssetPath] = Field(min_length=1, max_length=20000)

    @model_validator(mode="after")
    def saved_scene_paths(self):
        if any(not path.lower().endswith(".unity") for path in self.scenePaths):
            raise ValueError("Supply explicit saved Assets/*.unity scene paths.")
        if len(set(self.scenePaths)) != len(self.scenePaths):
            raise ValueError("Duplicate scene paths are not permitted.")
        return self


class ComponentObjectTarget(StrictModel):
    assetPath: StrictStr = ""
    objectId: OperationIdentity

    @model_validator(mode="after")
    def optional_path(self):
        if self.assetPath:
            _asset_path(self.assetPath)
        return self


class ComponentEditParameters(StrictModel):
    scope: Literal["prefab", "scene"] = "prefab"
    action: Literal["add", "remove"]
    componentType: OperationIdentity
    targets: list[ComponentObjectTarget] = Field(min_length=1, max_length=20000)

    @model_validator(mode="after")
    def prefab_path_required(self):
        if self.scope == "prefab" and any(not target.assetPath for target in self.targets):
            raise ValueError("Prefab component edits require assetPath for every target.")
        return self


Compression = Literal["Uncompressed", "Compressed", "CompressedHQ", "CompressedLQ"]


def _power_of_two(value: int) -> int:
    if value & (value - 1):
        raise ValueError("Texture maxSize must be a power of two.")
    return value


TextureSize = Annotated[StrictInt, Field(ge=32, le=16384), AfterValidator(_power_of_two)]


class TextureImporterChanges(StrictModel):
    setMaxSize: StrictBool = False
    maxSize: TextureSize = 2048
    setCompression: StrictBool = False
    compression: Compression = "Compressed"
    setMipMap: StrictBool = False
    mipMap: StrictBool = True
    setReadWrite: StrictBool = False
    readWrite: StrictBool = False


class TexturePlatformChanges(StrictModel):
    platform: OperationIdentity
    setMaxSize: StrictBool = False
    maxSize: TextureSize = 2048
    setFormat: StrictBool = False
    format: OperationIdentity = "Automatic"
    setCompression: StrictBool = False
    compression: Compression = "Compressed"
    setCompressionQuality: StrictBool = False
    compressionQuality: StrictInt = Field(default=50, ge=0, le=100)


class ImporterScope(StrictModel):
    paths: list[ScopePath] = Field(min_length=1, max_length=20000)
    recursive: StrictBool = True


class TextureImporterParameters(ImporterScope):
    changes: TextureImporterChanges = Field(default_factory=TextureImporterChanges)
    platforms: list[TexturePlatformChanges] = Field(default_factory=list)


class TexturePlatformClearParameters(ImporterScope):
    platforms: list[OperationIdentity] = Field(min_length=1)


class ModelImporterParameters(ImporterScope):
    setReadWrite: StrictBool = False
    readWrite: StrictBool = False
    setMaterialImportMode: StrictBool = False
    materialImportMode: Literal["None", "ImportStandard", "ImportViaMaterialDescription"] = "ImportStandard"
    setImportAnimation: StrictBool = False
    importAnimation: StrictBool = True


OPERATION_MODELS = {
    "asset_verify": AssetVerificationParameters,
    "asset_create": AssetCreateParameters,
    "asset_copy": AssetTransferParameters,
    "asset_move": AssetTransferParameters,
    "asset_delete": AssetTargetsParameters,
    "asset_reimport": AssetTargetsParameters,
    "atlas_pack": AtlasPackParameters,
    "project_action": ProjectActionParameters,
    "animation_sprite_replace": AnimationSpriteParameters,
    "selectable_sprite_replace": SelectableSpriteParameters,
    "tilemap_replace": TilemapParameters,
    "prefab_fields": PrefabFieldsParameters,
    "collider_trigger_off": ColliderTriggerOffParameters,
    "reference_replace": ReferenceReplaceParameters,
    "prefab_override": PrefabOverrideParameters,
    "missing_reference": MissingReferenceParameters,
    "missing_script": MissingScriptParameters,
    "scene_fields": SceneFieldsParameters,
    "scene_reference_replace": SceneReferenceReplaceParameters,
    "scene_save": SceneSaveParameters,
    "component_edit": ComponentEditParameters,
    "texture_importer": TextureImporterParameters,
    "texture_platform_clear": TexturePlatformClearParameters,
    "model_importer": ModelImporterParameters,
}


def parameters_json(operation_id: str, value: dict) -> str:
    payload = OPERATION_MODELS[operation_id].model_validate(value).model_dump()
    # Dynamic parameters belong only to explicitly registered template/action schemas.
    # Built-in operation fields stay statically typed; no raw code or method dispatch is added.
    if operation_id in {"asset_create", "project_action"}:
        payload["parametersJson"] = json.dumps(payload.pop("parameters"), ensure_ascii=False, allow_nan=False)
    return json.dumps(payload, ensure_ascii=False, allow_nan=False)
