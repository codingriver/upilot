"""Strict, side-effect-free AssetProbe wire validation shared by tools and domain."""
from __future__ import annotations

from typing import Annotated, Literal
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field, StrictBool, StrictInt, StrictStr, model_validator


class StrictModel(BaseModel):
    model_config = ConfigDict(extra="forbid", strict=True)


def inline_model_schema(model):
    schema = model.model_json_schema()
    definitions = schema.pop("$defs", {})

    def expand(value):
        if isinstance(value, dict):
            if "$ref" in value:
                return expand(definitions[value["$ref"].rsplit("/", 1)[-1]])
            return {key: expand(child) for key, child in value.items()}
        return [expand(child) for child in value] if isinstance(value, list) else value

    return expand(schema)


FORWARD = {"DirectDependency", "RecursiveDependency", "DependencyHierarchy"}
REVERSE = {"DirectReverseDependency", "RecursiveReverseDependency", "ReverseDependencyHierarchy", "SpriteExactReference"}
PREFAB = {"PrefabNested", "PrefabVariant", "PrefabOverride", "PrefabReference"}
SCENE = {"SceneObjectReference", "SceneObjectStatistics"}
OBJECT = {"ComponentUsage", "MissingScript", "MissingSprite", "MissingReference", "HierarchyConvention", "UITextLocalization"}
AUDIT_TYPES = FORWARD | REVERSE | PREFAB | SCENE | OBJECT | {"PrefabDependencyHealth", "PrefabColliderStatistics", "CleanupCandidates", "DependencyManifest"}
OBJECT_SCOPES = {"PrefabFolder", "SelectedPrefab", "CurrentScene", "LoadedScenes", "SelectedRoot"}
AuditType = Literal["DirectDependency", "RecursiveDependency", "DependencyHierarchy",
    "DirectReverseDependency", "RecursiveReverseDependency", "ReverseDependencyHierarchy", "SpriteExactReference",
    "PrefabNested", "PrefabVariant", "PrefabOverride", "PrefabReference", "PrefabDependencyHealth",
    "SceneObjectReference", "SceneObjectStatistics", "ComponentUsage", "MissingScript", "MissingSprite",
    "MissingReference", "HierarchyConvention", "UITextLocalization", "PrefabColliderStatistics", "CleanupCandidates", "DependencyManifest"]


def canonical_scan_id(value: str) -> str:
    if not isinstance(value, str) or len(value) != 36:
        raise ValueError("scanId must be a hyphenated UUID.")
    identity = str(UUID(value))
    if identity != value.lower():
        raise ValueError("scanId must be a hyphenated UUID.")
    return identity


def project_path(value: str) -> bool:
    return bool(value and "\\" not in value and ":" not in value and "\x00" not in value
                and value.split("/")[0] in {"Assets", "Packages"}
                and all(part not in {"", ".", ".."} for part in value.split("/")))


class AuditScope(StrictModel):
    kind: Literal["AssetSet", "AssetFolder", "Asset", "AssetSearch", "PrefabFolder", "SelectedPrefab", "CurrentScene", "LoadedScenes", "SelectedRoot"]
    folder: StrictStr = ""
    targetAssetPath: StrictStr = ""
    targetGuid: StrictStr = ""
    targetLocalFileId: StrictStr = ""
    rootGlobalObjectId: StrictStr = ""
    targetGlobalObjectId: StrictStr = ""

    @model_validator(mode="after")
    def validate_scope(self):
        for field in ("folder", "targetAssetPath"):
            value = getattr(self, field)
            if value and not project_path(value):
                raise ValueError(f"{field} must be a normalized Assets/ or Packages/ path.")
        if self.targetGuid and (len(self.targetGuid) != 32 or any(c not in "0123456789abcdefABCDEF" for c in self.targetGuid)):
            raise ValueError("targetGuid must contain 32 hexadecimal characters.")
        if self.targetLocalFileId and (not self.targetLocalFileId.lstrip("-").isdigit() or not -(2**63) <= int(self.targetLocalFileId) < 2**63):
            raise ValueError("targetLocalFileId must be a signed 64-bit decimal string.")
        if self.kind in {"Asset", "AssetSearch", "SelectedPrefab"} and not (self.targetAssetPath or self.targetGuid):
            raise ValueError("This scope requires targetAssetPath or targetGuid.")
        if self.kind in {"AssetFolder", "PrefabFolder", "AssetSearch"} and not self.folder:
            raise ValueError("This scope requires an explicit folder.")
        if self.kind == "SelectedRoot" and not self.rootGlobalObjectId:
            raise ValueError("SelectedRoot requires rootGlobalObjectId; current Selection is not used.")
        if self.rootGlobalObjectId and self.kind != "SelectedRoot":
            raise ValueError("rootGlobalObjectId is only valid for SelectedRoot.")
        if self.folder and self.kind not in {"AssetFolder", "PrefabFolder", "AssetSearch"}:
            raise ValueError("folder is not valid for this scope.")
        if (self.targetAssetPath or self.targetGuid or self.targetLocalFileId) and self.kind not in {"Asset", "AssetSearch", "SelectedPrefab"}:
            raise ValueError("Asset target fields are not valid for this scope.")
        if self.kind == "SelectedPrefab" and self.targetAssetPath and not self.targetAssetPath.lower().endswith(".prefab"):
            raise ValueError("SelectedPrefab requires a .prefab asset.")
        return self


class AuditRule(StrictModel):
    enabled: StrictBool = True
    name: StrictStr = ""
    target: Literal["Any", "AssetPath", "ScenePath", "HierarchyPath", "ComponentType", "ResultType", "Name", "Detail", "DependencyPath", "LayerTag"] = "Any"
    matchType: Literal["Contains", "StartsWith", "EndsWith", "Equals", "Wildcard", "Regex"] = "Contains"
    pattern: StrictStr = Field(default="", max_length=4096)
    matchCase: StrictBool = False
    note: StrictStr = ""


class AuditRuleTemplate(StrictModel):
    enableIgnoreRules: StrictBool = True
    enableWhitelistRules: StrictBool = False
    useWhitelistAsScanScope: StrictBool = True
    showIgnoredResults: StrictBool = False
    ignoreRules: list[AuditRule] = Field(default_factory=list, max_length=256)
    whitelistRules: list[AuditRule] = Field(default_factory=list, max_length=256)


class AuditRules(StrictModel):
    source: Literal["none", "inline"] = "none"
    template: AuditRuleTemplate | None = None

    @model_validator(mode="after")
    def validate_source(self):
        if (self.source == "inline") != (self.template is not None):
            raise ValueError("inline requires template; none forbids template.")
        return self


class AuditOptions(StrictModel):
    rootAssets: list[StrictStr] = Field(default_factory=list)
    keepPaths: list[StrictStr] = Field(default_factory=list)
    reviewPaths: list[StrictStr] = Field(default_factory=list)
    includeInactive: StrictBool = True
    includeDisabled: StrictBool = True
    includePackages: StrictBool = False
    includeLoadedScenes: StrictBool = True
    filterScripts: StrictBool = True
    filterCode: StrictBool = True
    maxDepth: StrictInt = Field(default=0, ge=0, le=10000)
    strategy: Literal["GuidIndex", "Hybrid", "UnityAssetDatabase"] = "Hybrid"
    componentType: StrictStr = ""
    checkImage: StrictBool = True
    checkSpriteRenderer: StrictBool = True
    checkCustomSprite: StrictBool = True
    includePropertyOverrides: StrictBool = True
    includeAddedComponents: StrictBool = True
    includeRemovedComponents: StrictBool = True
    includeAddedObjects: StrictBool = True
    includeAnimator: StrictBool = True
    highFanIn: StrictInt = Field(default=10, ge=1, le=1000000)
    highFanOut: StrictInt = Field(default=10, ge=1, le=1000000)
    reportRoots: StrictBool = False
    reportLeaves: StrictBool = False
    reportIsolated: StrictBool = True
    allowedLayers: StrictStr = ""
    allowedTags: StrictStr = ""
    nameRegex: StrictStr = Field(default="", max_length=4096)
    defaultNames: StrictStr = "GameObject,Image,Text,Button,Panel"
    checkUnnamedLayer: StrictBool = True
    checkWhitespace: StrictBool = True
    checkDefaultNames: StrictBool = True
    checkDuplicateSiblings: StrictBool = True
    includeTmp: StrictBool = True
    checkHardcoded: StrictBool = True
    checkEmpty: StrictBool = True
    checkDuplicate: StrictBool = True
    checkDisabled: StrictBool = True
    ignoreNumericOnly: StrictBool = True
    maxLength: StrictInt = Field(default=80, ge=0, le=1000000)
    localizationComponents: StrictStr = "LocalizeStringEvent,LocalizedText,LocalizationText"
    localizationKeyRegex: StrictStr = Field(default="", max_length=4096)


def allowed_options(mode: str) -> set[str]:
    if mode == "DependencyManifest":
        return {"rootAssets"}
    if mode == "CleanupCandidates":
        return {"keepPaths", "reviewPaths"}
    if mode in FORWARD:
        return {"includePackages", "filterScripts", "filterCode", "strategy"} | ({"maxDepth"} if mode != "DirectDependency" else set())
    if mode in REVERSE:
        return {"includePackages", "includeLoadedScenes"} | ({"strategy"} if mode != "SpriteExactReference" else set()) | ({"maxDepth"} if mode in {"RecursiveReverseDependency", "ReverseDependencyHierarchy"} else set())
    common = set() if mode in PREFAB or mode == "PrefabDependencyHealth" else {"includeInactive"}
    return common | {
        "PrefabOverride": {"includePropertyOverrides", "includeAddedComponents", "includeRemovedComponents", "includeAddedObjects", "includeAnimator"},
        "PrefabDependencyHealth": {"highFanIn", "highFanOut", "reportRoots", "reportLeaves", "reportIsolated"},
        "ComponentUsage": {"componentType", "includeDisabled"},
        "MissingSprite": {"checkImage", "checkSpriteRenderer", "checkCustomSprite"},
        "HierarchyConvention": {"allowedLayers", "allowedTags", "nameRegex", "defaultNames", "checkUnnamedLayer", "checkWhitespace", "checkDefaultNames", "checkDuplicateSiblings"},
        "UITextLocalization": {"includeTmp", "checkHardcoded", "checkEmpty", "checkDuplicate", "checkDisabled", "ignoreNumericOnly", "maxLength", "localizationComponents", "localizationKeyRegex"},
    }.get(mode, set())


class AuditScanRequest(StrictModel):
    scanId: StrictStr
    expectedServerLifecycleId: StrictStr = Field(min_length=1, max_length=128)
    auditType: AuditType
    scope: AuditScope
    options: AuditOptions = Field(default_factory=AuditOptions)
    rules: AuditRules = Field(default_factory=AuditRules)
    timeoutSec: StrictInt = Field(default=600, ge=60, le=7200)

    @model_validator(mode="after")
    def validate_scan(self):
        self.scanId = canonical_scan_id(self.scanId)
        mode = self.auditType
        if mode not in AUDIT_TYPES:
            raise ValueError("auditType must be an executable AuditMode name.")
        scopes = ({"AssetSet"} if mode == "DependencyManifest" else {"AssetFolder"} if mode == "CleanupCandidates" else {"Asset"} if mode in FORWARD else {"AssetSearch"} if mode in REVERSE else
                  {"PrefabFolder", "SelectedPrefab"} if mode in PREFAB else
                  {"CurrentScene", "LoadedScenes", "SelectedRoot"} if mode in SCENE else
                  {"PrefabFolder"} if mode == "PrefabDependencyHealth" else
                  OBJECT_SCOPES - {"LoadedScenes"} if mode == "PrefabColliderStatistics" else OBJECT_SCOPES)
        if self.scope.kind not in scopes:
            raise ValueError("The selected scope is unsupported by this auditType.")
        if mode == "DependencyManifest":
            if not self.options.rootAssets or any(not (project_path(x) or len(x) == 32 and all(c in "0123456789abcdefABCDEF" for c in x)) for x in self.options.rootAssets):
                raise ValueError("rootAssets requires explicit asset paths or GUIDs.")
        if mode == "CleanupCandidates":
            if self.scope.folder.split("/")[0] != "Assets":
                raise ValueError("CleanupCandidates requires a candidate folder under Assets.")
            for entry in self.options.keepPaths + self.options.reviewPaths:
                is_guid = len(entry) == 32 and all(ch in "0123456789abcdefABCDEF" for ch in entry)
                if not project_path(entry) and not is_guid:
                    raise ValueError("Cleanup roots must be normalized asset paths or GUIDs.")
        if mode == "SpriteExactReference" and not self.scope.targetLocalFileId:
            raise ValueError("SpriteExactReference requires an explicit targetLocalFileId.")
        if mode == "SceneObjectReference" and not self.scope.targetGlobalObjectId:
            raise ValueError("SceneObjectReference requires targetGlobalObjectId.")
        if mode != "SceneObjectReference" and self.scope.targetGlobalObjectId:
            raise ValueError("targetGlobalObjectId is only valid for SceneObjectReference.")
        invalid = self.options.model_fields_set - allowed_options(mode)
        if invalid:
            raise ValueError("Unsupported audit options: " + ", ".join(sorted(invalid)))
        if mode == "ComponentUsage" and not self.options.componentType.strip():
            raise ValueError("ComponentUsage requires componentType.")
        return self

    def wire(self) -> dict:
        result = self.model_dump()
        result["options"] = self.options.model_dump(include=allowed_options(self.auditType))
        return result


class AuditResultFilters(StrictModel):
    status: Literal["", "Info", "Warning", "Error"] = ""
    resultType: StrictStr = ""
    componentType: StrictStr = ""
    isTrigger: StrictBool | None = None
    enabled: StrictBool | None = None
    active: StrictBool | None = None
    hasRigidbody: StrictBool | None = None


class AuditResultsRequest(StrictModel):
    scanId: StrictStr
    pageSize: StrictInt = Field(default=200, ge=1, le=1000)
    view: Literal["detail", "prefabSummary"] = "detail"
    filters: AuditResultFilters = Field(default_factory=AuditResultFilters)
    search: StrictStr = Field(default="", max_length=4096)
    sortBy: Literal["Default", "Name", "Type", "Path", "Depth", "Status", "Size"] = "Default"
    descending: StrictBool = False
    continuationToken: StrictStr = Field(default="", max_length=512)

    @model_validator(mode="after")
    def validate_identity(self):
        self.scanId = canonical_scan_id(self.scanId)
        return self


OperationIdentity = Annotated[StrictStr, Field(min_length=1, max_length=128, pattern=r"\S")]


class SpriteAssetReference(StrictModel):
    guid: StrictStr = Field(pattern=r"^[0-9a-fA-F]{32}$")
    localFileId: StrictStr = Field(pattern=r"^-?[0-9]+$")

    @model_validator(mode="after")
    def validate_file_id(self):
        if not -(2**63) <= int(self.localFileId) < 2**63 or int(self.localFileId) == 0:
            raise ValueError("localFileId must be a nonzero signed 64-bit decimal string.")
        return self


class SpriteReplacePreviewRequest(StrictModel):
    requestId: OperationIdentity
    expectedServerLifecycleId: OperationIdentity
    source: SpriteAssetReference
    target: SpriteAssetReference
    paths: list[StrictStr] = Field(min_length=1)
    recursive: StrictBool = True
    includeInactive: StrictBool = True
    includeSpriteRenderer: StrictBool = True
    includeImage: StrictBool = True
    selectedItemIds: list[StrictStr] | None = None

    @model_validator(mode="after")
    def validate_scope(self):
        if any(not project_path(path) or path.split("/")[0] != "Assets" for path in self.paths):
            raise ValueError("paths must contain normalized Assets paths.")
        if not self.includeSpriteRenderer and not self.includeImage:
            raise ValueError("Select at least one supported component type.")
        return self


class SpriteReplaceApplyRequest(StrictModel):
    requestId: OperationIdentity
    expectedServerLifecycleId: OperationIdentity
    planId: OperationIdentity
    token: OperationIdentity


class AssetOperationQuery(StrictModel):
    taskIdOrRequestId: OperationIdentity


class AssetOperationResultsRequest(AssetOperationQuery):
    offset: StrictInt = Field(default=0, ge=0)
    limit: StrictInt = Field(default=100, ge=1, le=500)
