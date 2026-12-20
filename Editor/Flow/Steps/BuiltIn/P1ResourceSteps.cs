using CodingRiver.UPilot.Flow;
using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Flow
{
    internal sealed class ThinResourceArguments
    {
        internal string name, primitiveType, scenePath, prefabPath, parentFolder, newFolderName, sourceInstanceId, componentType;
        internal string sourcePath, destinationPath, assetPath, expectedGuid;
        internal string tag, materialPath, shaderName;
        internal int layer = -1, isStatic = -1, materialIndex;
        internal int componentIndex = -1;
        internal FlowObjectSelector target, parent;

        internal static string[] Fields(string kind) => kind switch
        {
            "scene_save" => new[] { "scenePath" },
            "object_create" => new[] { "name", "primitiveType", "parent" },
            "object_delete" => new[] { "target", "sourceInstanceId" },
            "component_add" => new[] { "target", "sourceInstanceId", "componentType" },
            "component_remove" => new[] { "target", "sourceInstanceId", "componentType", "componentIndex" },
            "prefab_instantiate" => new[] { "prefabPath", "parent" },
            "asset_create_folder" => new[] { "parentFolder", "newFolderName" },
            "asset_copy" => new[] { "sourcePath", "destinationPath" },
            "asset_move" => new[] { "sourcePath", "destinationPath", "expectedGuid" },
            "asset_delete" => new[] { "assetPath", "expectedGuid", "sourceInstanceId" },
            "object_duplicate" => new[] { "target", "sourceInstanceId" },
            "object_modify" => new[] { "target", "sourceInstanceId", "name", "tag", "layer", "isStatic" },
            "prefab_create" => new[] { "target", "sourceInstanceId", "prefabPath" },
            "material_create" => new[] { "materialPath", "shaderName" },
            "material_assign" => new[] { "target", "sourceInstanceId", "materialPath", "materialIndex" },
            _ => throw new FormatException("Unknown thin resource Step.")
        };

        internal static ThinResourceArguments Parse(string json, string kind)
        {
            var root = FlowCapabilityJson.Object(json, Fields(kind));
            var a = new ThinResourceArguments();
            if (kind == "asset_copy" || kind == "asset_move")
            {
                a.sourcePath = FlowCapabilityJson.String(root, "sourcePath", required: true);
                a.destinationPath = FlowCapabilityJson.String(root, "destinationPath", required: true);
                UPilotAssetService.ValidateStepAssetPath(a.sourcePath);
                UPilotAssetService.ValidateStepAssetPath(a.destinationPath);
                if (string.Equals(a.sourcePath, a.destinationPath, StringComparison.OrdinalIgnoreCase))
                    throw new FormatException("Source and destination must be different asset paths.");
                if (root.Element("expectedGuid") != null)
                {
                    a.expectedGuid = FlowCapabilityJson.String(root, "expectedGuid", required: true);
                    FlowTargetService.ValidateGuid(a.expectedGuid);
                }
            }
            else if (kind == "asset_delete")
            {
                if (root.Element("sourceInstanceId") != null)
                {
                    a.sourceInstanceId = FlowCapabilityJson.String(root, "sourceInstanceId", required: true);
                    if (root.Element("assetPath") != null || root.Element("expectedGuid") != null)
                        throw new FormatException("Specify assetPath plus expectedGuid, or sourceInstanceId, never both.");
                }
                else
                {
                    a.assetPath = FlowCapabilityJson.String(root, "assetPath", required: true);
                    a.expectedGuid = FlowCapabilityJson.String(root, "expectedGuid", required: true);
                    UPilotAssetService.ValidateStepAssetPath(a.assetPath);
                    FlowTargetService.ValidateGuid(a.expectedGuid);
                }
            }
            else if (kind == "material_create")
            {
                a.materialPath = FlowCapabilityJson.String(root, "materialPath", required: true);
                UPilotAssetService.ValidateStepAssetPath(a.materialPath);
                AssetPath(a.materialPath, ".mat");
                a.shaderName = FlowCapabilityJson.String(root, "shaderName", required: true);
            }
            else if (kind == "scene_save")
            {
                a.scenePath = FlowCapabilityJson.String(root, "scenePath", required: true);
                AssetPath(a.scenePath, ".unity");
            }
            else if (kind == "object_create")
            {
                a.name = FlowCapabilityJson.String(root, "name", required: true);
                a.primitiveType = FlowCapabilityJson.String(root, "primitiveType");
                if (!string.IsNullOrEmpty(a.primitiveType) && (!Enum.TryParse(a.primitiveType, true, out PrimitiveType primitive)
                    || !Enum.IsDefined(typeof(PrimitiveType), primitive) || int.TryParse(a.primitiveType, out _)))
                    throw new FormatException("primitiveType must be a named Unity PrimitiveType.");
            }
            else if (kind == "prefab_instantiate")
            {
                a.prefabPath = FlowCapabilityJson.String(root, "prefabPath", required: true);
                AssetPath(a.prefabPath, ".prefab");
            }
            else if (kind == "asset_create_folder")
            {
                a.parentFolder = FlowCapabilityJson.String(root, "parentFolder", required: true);
                AssetPath(a.parentFolder, null);
                a.newFolderName = FlowCapabilityJson.String(root, "newFolderName", required: true);
                if (a.newFolderName != a.newFolderName.Trim() || a.newFolderName == "." || a.newFolderName == ".."
                    || a.newFolderName.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
                    throw new FormatException("newFolderName must be one valid folder name.");
            }
            else
            {
                a.sourceInstanceId = FlowCapabilityJson.String(root, "sourceInstanceId");
                if (root.Element("sourceInstanceId") != null && string.IsNullOrWhiteSpace(a.sourceInstanceId))
                    throw new FormatException("sourceInstanceId must be nonempty.");
                if ((root.Element("target") != null) == !string.IsNullOrEmpty(a.sourceInstanceId))
                    throw new FormatException("Specify exactly one target or sourceInstanceId.");
                if (root.Element("target") != null) a.target = FlowTargetJson.Selector(root.Element("target"));
                if (kind == "object_modify")
                {
                    if (root.Element("name") != null) a.name = FlowCapabilityJson.String(root, "name", required: true);
                    if (root.Element("tag") != null) a.tag = FlowCapabilityJson.String(root, "tag", required: true);
                    if (root.Element("layer") != null)
                    {
                        a.layer = FlowCapabilityJson.Integer(root, "layer");
                        if (a.layer < 0 || a.layer > 31) throw new FormatException("layer must be between 0 and 31.");
                    }
                    if (root.Element("isStatic") != null) a.isStatic = FlowCapabilityJson.Boolean(root, "isStatic") ? 1 : 0;
                    if (a.name == null && a.tag == null && a.layer < 0 && a.isStatic < 0)
                        throw new FormatException("object_modify requires at least one supported field.");
                }
                else if (kind == "prefab_create")
                {
                    a.prefabPath = FlowCapabilityJson.String(root, "prefabPath", required: true);
                    UPilotAssetService.ValidateStepAssetPath(a.prefabPath);
                    AssetPath(a.prefabPath, ".prefab");
                }
                else if (kind == "material_assign")
                {
                    a.materialPath = FlowCapabilityJson.String(root, "materialPath", required: true);
                    UPilotAssetService.ValidateStepAssetPath(a.materialPath);
                    AssetPath(a.materialPath, ".mat");
                    a.materialIndex = FlowCapabilityJson.Integer(root, "materialIndex", 0);
                    if (a.materialIndex < 0) throw new FormatException("materialIndex must be nonnegative.");
                }
                if (kind == "component_add" || kind == "component_remove")
                {
                    if (kind == "component_remove" && !string.IsNullOrEmpty(a.sourceInstanceId))
                    {
                        if (root.Element("componentType") != null || root.Element("componentIndex") != null)
                            throw new FormatException("A component creation source supplies its exact type and identity.");
                    }
                    else
                    {
                        a.componentType = FlowCapabilityJson.String(root, "componentType", required: true);
                        if (!a.componentType.Contains(".")) throw new FormatException("componentType requires its fully qualified name.");
                        if (kind == "component_remove")
                        {
                            a.componentIndex = FlowCapabilityJson.Integer(root, "componentIndex");
                            if (root.Element("componentIndex") != null && a.componentIndex < 0)
                                throw new FormatException("componentIndex must be nonnegative.");
                        }
                    }
                }
            }
            if (root.Element("parent") != null) a.parent = FlowTargetJson.Selector(root.Element("parent"));
            return a;
        }

        private static void AssetPath(string value, string extension)
        {
            if (value != value.Trim() || value.Contains("\\") || !(value == "Assets" || value.StartsWith("Assets/", StringComparison.Ordinal))
                || value.Split('/').Any(p => p.Length == 0 || p == "." || p == "..")
                || extension != null && !value.EndsWith(extension, StringComparison.OrdinalIgnoreCase))
                throw new FormatException("An exact project Assets path" + (extension == null ? "" : " ending in " + extension) + " is required.");
        }
    }

    [Serializable]
    internal sealed class ThinResourceCheckpoint
    {
        public string arguments, reason, componentId, receiptJson, assetPath, assetGuid;
        public bool intent, confirmed, changed;
        public FlowObjectBinding binding;
    }

    /// <summary>One shared-service call per Execute. Cleanup never restores business state.</summary>
    public abstract partial class ThinResourceStep : FlowPhasedStepBase, IFlowStepMetadataProvider, IFlowPhaseContinuationStep
    {
        protected abstract string Kind { get; }
        private Task<AssetMutationResultPayload> _assetTransfer;
        private CancellationTokenSource _assetTransferCancellation;
        private ThinResourceArguments _assetTransferArguments;
        private string _assetTransferSourceGuid;
        private FlowCreatedTargetRecord _assetCreation;
        private ThinResourceCheckpoint _assetMove;
        private bool _assetTransferObserved;

        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try
            {
                var a = ThinResourceArguments.Parse(arguments, Kind);
                if (!string.IsNullOrEmpty(a.sourceInstanceId))
                {
                    if (Kind == "asset_delete") FlowCreatedTargets.ValidateAssetSource(a.sourceInstanceId, instanceId, contextJson);
                    else FlowCreatedTargets.ValidateSource(a.sourceInstanceId, instanceId, contextJson, Kind == "component_remove");
                }
                return ValidationOk();
            }
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException)
            { return ValidationError("STEP_RESOURCE_ARGUMENT_INVALID", ex.Message); }
        }

        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            var a = ThinResourceArguments.Parse(arguments, Kind);
            if (AcceptedExecution) { PrepareFlowResource(runId, instanceId, contextJson, arguments, a); return; }
            UPilotEditorAutomationService.RequireMutationAllowed();
            if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPaused)
                throw FlowCreatedTargets.Error("STEP_RESOURCE_EDIT_MODE_REQUIRED", "This Step requires stable EditMode.");
            try
            {
                if (Kind == "asset_copy" || Kind == "asset_move")
                {
                    CopyOrMoveAsset(runId, instanceId, contextJson, arguments, a);
                    return; // Poll observes the one asynchronous dispatch before committing its receipt.
                }
                else if (Kind == "asset_delete")
                    DeleteAsset(runId, instanceId, contextJson, arguments, a);
                else if (Kind == "object_create" || Kind == "prefab_instantiate")
                    CreateObject(runId, instanceId, contextJson, arguments, a);
                else if (Kind == "object_duplicate")
                    DuplicateObject(runId, instanceId, contextJson, arguments, a);
                else if (Kind == "object_modify" || Kind == "material_assign")
                    ModifyObject(runId, instanceId, contextJson, arguments, a);
                else if (Kind == "prefab_create" || Kind == "material_create")
                    CreateAsset(runId, instanceId, contextJson, arguments, a);
                else if (Kind == "component_add")
                    AddComponent(runId, instanceId, contextJson, arguments, a);
                else if (Kind == "object_delete" || Kind == "component_remove")
                    Remove(runId, instanceId, contextJson, arguments, a);
                else if (Kind == "scene_save")
                {
                    var scene = FlowTargetService.ResolveScene(a.scenePath);
                    if (!scene.isLoaded) throw FlowCreatedTargets.Error("STEP_SCENE_NOT_LOADED", "The selected scene must already be loaded.");
                    var evidence = new ThinResourceCheckpoint { arguments = arguments, intent = true };
                    SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
                    var actual = UPilotSceneService.SaveScene(a.scenePath);
                    evidence.receiptJson = JsonUtility.ToJson(actual);
                    evidence.confirmed = actual.isLoaded && !actual.isDirty && actual.scenePath == a.scenePath;
                    evidence.changed = true;
                    SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
                    if (!evidence.confirmed) throw FlowCreatedTargets.Error("STEP_SCENE_SAVE_UNVERIFIED", "Scene save readback did not match the requested saved scene.");
                }
                else CreateFolder(runId, instanceId, contextJson, arguments, a);
                Succeed();
            }
            catch (FlowStepException) { throw; }
            catch (Exception ex) { throw new FlowStepException("STEP_RESOURCE_OPERATION_FAILED", Kind + " failed; the action will not be replayed.", ex); }
        }

        private FlowCreatedTargetRecord BeginCreation(string runId, string instanceId, string contextJson, string arguments)
        {
            var shared = FlowStepJsonCodec.ParseObject(contextJson).Element("shared");
            if (shared == null) throw new FormatException("Missing shared checkpoint context.");
            if (FlowSchemaApi.Property(shared, FlowCreatedTargets.Key(instanceId)) != null)
                throw FlowCreatedTargets.Error("STEP_CREATED_SOURCE_CONFLICT", "The creation receipt already exists; creation will not be replayed.");
            var record = new FlowCreatedTargetRecord { runId = runId, sourceInstanceId = instanceId,
                sourceStepId = "upilot." + Kind, arguments = arguments, intent = true };
            SaveCreated(runId, instanceId, record);
            return record;
        }

        private static void SaveCreated(string runId, string instanceId, FlowCreatedTargetRecord record)
        {
            string json = JsonUtility.ToJson(record);
            SaveSharedValue(runId, instanceId, FlowCreatedTargets.Key(instanceId), json);
            SaveCheckpoint(runId, instanceId, json);
        }

        private static void RecordObject(string runId, string instanceId, FlowCreatedTargetRecord record, GameObject go, Component component = null)
        {
            if (go == null) throw FlowCreatedTargets.Error("STEP_CREATED_OUTCOME_UNKNOWN", "The created object was destroyed before its identity could be recorded.");
            record.created = true;
            record.instanceId = UPilotEntityIds.ToWireId(go).ToString(CultureInfo.InvariantCulture);
            record.selector = new FlowObjectSelector { instanceId = record.instanceId };
            if (component != null)
            {
                record.componentId = UPilotEntityIds.ToWireId(component).ToString(CultureInfo.InvariantCulture);
                record.componentType = component.GetType().FullName;
            }
            SaveCreated(runId, instanceId, record); // Preserve the returned identity even if scope/readback verification fails.
            record.binding = FlowTargetService.BindObject(go);
            record.identityRecorded = true;
            SaveCreated(runId, instanceId, record);
        }

        private static GameObject Parent(ThinResourceArguments a)
        {
            if (a.parent != null) return FlowTargetService.ResolveObject(a.parent);
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded || EditorSceneManager.IsPreviewScene(scene)
                || StageUtility.GetCurrentStageHandle() != StageUtility.GetMainStageHandle())
                throw FlowCreatedTargets.Error("STEP_TARGET_SCOPE_UNSUPPORTED", "Creation requires an ordinary loaded active scene.");
            return null;
        }

        private void CreateObject(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            var parent = Parent(a);
            if (Kind == "prefab_instantiate" && AssetDatabase.LoadAssetAtPath<GameObject>(a.prefabPath) == null)
                throw FlowCreatedTargets.Error("STEP_PREFAB_NOT_FOUND", "The exact prefab asset does not exist.");
            var record = BeginCreation(runId, instanceId, contextJson, arguments);
            GameObject go = Kind == "object_create"
                ? UPilotGameObjectService.CreateGameObject(new GameObjectCreatePayload { name = a.name,
                    primitiveType = a.primitiveType, parentId = UPilotEntityIds.ToWireId(parent) }, true)
                : UPilotPrefabService.InstantiatePrefab(new PrefabInstantiatePayload { prefabPath = a.prefabPath,
                    parentId = UPilotEntityIds.ToWireId(parent) }, true);
            RecordObject(runId, instanceId, record, go);
            record.confirmed = go != null && (Kind != "object_create" || go.name == a.name)
                && (parent == null ? go.transform.parent == null : go.transform.parent == parent.transform);
            if (Kind == "prefab_instantiate")
                record.confirmed &= PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go) == a.prefabPath;
            SaveCreated(runId, instanceId, record);
            if (!record.confirmed) throw FlowCreatedTargets.Error("STEP_CREATED_UNVERIFIED", "Creation returned but its actual object did not match the request.");
        }

        private static GameObject Target(string runId, string contextJson, ThinResourceArguments a) =>
            string.IsNullOrEmpty(a.sourceInstanceId) ? FlowTargetService.ResolveObject(a.target)
                : FlowCreatedTargets.ResolveObject(FlowCreatedTargets.Read(contextJson, runId, a.sourceInstanceId, false));

        private void DuplicateObject(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            var original = Target(runId, contextJson, a);
            var parent = original.transform.parent;
            var scene = original.scene;
            FlowCreatedTargetRecord record = null;
            var clone = UPilotGameObjectService.DuplicateGameObject(UPilotEntityIds.ToWireId(original), true,
                () => record = BeginCreation(runId, instanceId, contextJson, arguments));
            RecordObject(runId, instanceId, record, clone);
            record.confirmed = clone != null && clone != original && clone.transform.parent == parent && clone.scene == scene;
            SaveCreated(runId, instanceId, record);
            if (!record.confirmed) throw FlowCreatedTargets.Error("STEP_CREATED_UNVERIFIED", "The returned clone did not preserve its source scene and parent.");
        }

        private void ModifyObject(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            var go = Target(runId, contextJson, a);
            var evidence = new ThinResourceCheckpoint { arguments = arguments, intent = true, binding = FlowTargetService.BindObject(go) };
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (Kind == "material_assign")
            {
                var actual = UPilotMaterialService.AssignMaterial(new MaterialAssignPayload {
                    targetGameObjectId = UPilotEntityIds.ToWireId(go), materialPath = a.materialPath, materialIndex = a.materialIndex }, true);
                evidence.receiptJson = JsonUtility.ToJson(actual);
                evidence.changed = actual.changed;
                evidence.confirmed = actual.verified;
            }
            else
            {
                bool changed = a.name != null && go.name != a.name || a.tag != null && go.tag != a.tag
                    || a.layer >= 0 && go.layer != a.layer || a.isStatic >= 0 && go.isStatic != (a.isStatic == 1);
                var actual = UPilotGameObjectService.ModifyGameObject(new GameObjectModifyPayload {
                    instanceId = UPilotEntityIds.ToWireId(go), name = a.name, tag = a.tag, layer = a.layer, isStatic = a.isStatic }, true);
                evidence.receiptJson = JsonUtility.ToJson(actual);
                evidence.changed = changed;
                evidence.confirmed = actual != null; // The shared strict method validates every requested field's readback.
            }
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (!evidence.confirmed) throw FlowCreatedTargets.Error("STEP_RESOURCE_MODIFY_UNVERIFIED", "The shared operation did not confirm its result.");
        }

        private void CreateAsset(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            var source = Kind == "prefab_create" ? Target(runId, contextJson, a) : null;
            string path = Kind == "prefab_create" ? a.prefabPath : a.materialPath;
            FlowCreatedTargetRecord record = null;
            void BeforeMutation()
            {
                record = BeginCreation(runId, instanceId, contextJson, arguments);
                record.assetPath = path;
                SaveCreated(runId, instanceId, record);
            }
            UnityEngine.Object asset = Kind == "prefab_create"
                ? UPilotPrefabService.CreatePrefab(new PrefabCreatePayload { sourceGameObjectId = UPilotEntityIds.ToWireId(source), prefabPath = path }, true, BeforeMutation)
                : UPilotMaterialService.CreateMaterial(new MaterialCreatePayload { materialPath = path, shaderName = a.shaderName }, true, BeforeMutation);
            if (asset == null) throw FlowCreatedTargets.Error("STEP_CREATED_OUTCOME_UNKNOWN", "The shared creation returned no asset identity.");
            record.created = true;
            record.instanceId = UPilotEntityIds.ToWireId(asset).ToString(CultureInfo.InvariantCulture);
            record.assetPath = AssetDatabase.GetAssetPath(asset);
            record.assetGuid = AssetDatabase.AssetPathToGUID(record.assetPath, AssetPathToGUIDOptions.OnlyExistingAssets);
            record.identityRecorded = !string.IsNullOrEmpty(record.assetGuid);
            SaveCreated(runId, instanceId, record);
            record.confirmed = record.identityRecorded && record.assetPath == path && AssetDatabase.LoadMainAssetAtPath(path) == asset;
            SaveCreated(runId, instanceId, record);
            if (!record.confirmed) throw FlowCreatedTargets.Error("STEP_CREATED_UNVERIFIED", "The actual created asset path and identity did not match.");
        }

        private void AddComponent(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            var go = string.IsNullOrEmpty(a.sourceInstanceId) ? FlowTargetService.ResolveObject(a.target)
                : FlowCreatedTargets.ResolveObject(FlowCreatedTargets.Read(contextJson, runId, a.sourceInstanceId, false));
            var record = BeginCreation(runId, instanceId, contextJson, arguments);
            var component = UPilotComponentService.AddComponent(new ComponentAddPayload {
                gameObjectId = UPilotEntityIds.ToWireId(go), componentType = a.componentType }, true);
            RecordObject(runId, instanceId, record, go, component);
            record.confirmed = component != null && component.gameObject == go && component.GetType().FullName == a.componentType;
            SaveCreated(runId, instanceId, record);
            if (!record.confirmed) throw FlowCreatedTargets.Error("STEP_CREATED_UNVERIFIED", "The created component identity or type did not match.");
        }

        private void Remove(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            bool component = Kind == "component_remove";
            GameObject go;
            Component selected = null;
            if (!string.IsNullOrEmpty(a.sourceInstanceId))
            {
                var record = FlowCreatedTargets.Read(contextJson, runId, a.sourceInstanceId, component, true, false);
                if (record == null) { NoOp(runId, instanceId, arguments, "NoCreationIntent"); return; }
                go = FlowCreatedTargets.ResolveObject(record, true);
                if (component && go != null) selected = FlowCreatedTargets.ResolveComponent(record, true);
                if (go == null || component && selected == null)
                { NoOp(runId, instanceId, arguments, "OwnedTargetAlreadyAbsent"); return; }
            }
            else
            {
                go = FlowTargetService.ResolveObject(a.target);
                if (component)
                {
                    selected = FlowTargetService.ResolveComponent(go, a.componentType, a.componentIndex);
                    if (selected == null) throw FlowCreatedTargets.Error("STEP_COMPONENT_NOT_FOUND", "The exact component does not exist.");
                }
            }
            if (selected is Transform) throw new FormatException("Transform and RectTransform cannot be removed.");
            var evidence = new ThinResourceCheckpoint { arguments = arguments, intent = true, binding = FlowTargetService.BindObject(go),
                componentId = selected == null ? "" : UPilotEntityIds.ToWireId(selected).ToString(CultureInfo.InvariantCulture) };
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (component)
            {
                evidence.receiptJson = JsonUtility.ToJson(UPilotComponentService.RemoveComponent(selected));
                evidence.confirmed = UPilotEntityIds.ObjectFromWireId(ulong.Parse(evidence.componentId, CultureInfo.InvariantCulture)) == null;
            }
            else
            {
                var result = UPilotGameObjectService.DeleteGameObject(UPilotEntityIds.ToWireId(go));
                evidence.receiptJson = JsonUtility.ToJson(result);
                evidence.confirmed = result.businessEffectVerified && !result.afterExists
                    && UPilotEntityIds.GameObjectFromWireId(ulong.Parse(evidence.binding.instanceId, CultureInfo.InvariantCulture)) == null;
            }
            evidence.changed = true;
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (!evidence.confirmed) throw FlowCreatedTargets.Error("STEP_RESOURCE_DELETE_UNVERIFIED", "The original target's absence was not confirmed.");
        }

        private static void NoOp(string runId, string instanceId, string arguments, string reason) =>
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(new ThinResourceCheckpoint {
                arguments = arguments, reason = reason, confirmed = true, changed = false }));

        private static void RequireGuid(AssetInfoPayload asset, string expectedGuid)
        {
            if (!string.IsNullOrEmpty(expectedGuid) && !string.Equals(asset.guid, expectedGuid, StringComparison.OrdinalIgnoreCase))
                throw FlowCreatedTargets.Error("STEP_ASSET_IDENTITY_MISMATCH", "The current asset GUID differs from the requested identity.");
        }

        private void CopyOrMoveAsset(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            if (_assetTransfer != null)
                throw FlowCreatedTargets.Error("STEP_ASSET_ALREADY_DISPATCHED", "The original asset transfer will not be replayed.");
            var source = UPilotAssetService.ReadStepAsset(a.sourcePath);
            if (AssetDatabase.IsValidFolder(source.assetPath))
                throw FlowCreatedTargets.Error("STEP_ASSET_SCOPE_UNSUPPORTED", "Copy and move require one ordinary asset file.");
            RequireGuid(source, a.expectedGuid);
            if (UPilotAssetService.ReadStepAsset(a.destinationPath, true) != null)
                throw FlowCreatedTargets.Error("STEP_ASSET_DESTINATION_EXISTS", "The exact destination already exists; it will not be overwritten.");
            string parent = a.destinationPath.Substring(0, a.destinationPath.LastIndexOf('/'));
            if (!AssetDatabase.IsValidFolder(parent))
                throw FlowCreatedTargets.Error("STEP_FOLDER_PARENT_MISSING", "The destination parent folder must already exist.");

            if (Kind == "asset_copy")
            {
                _assetCreation = BeginCreation(runId, instanceId, contextJson, arguments);
                _assetCreation.assetPath = a.destinationPath;
                SaveCreated(runId, instanceId, _assetCreation);
            }
            else
            {
                _assetMove = new ThinResourceCheckpoint { arguments = arguments, intent = true,
                    assetPath = source.assetPath, assetGuid = source.guid };
                SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(_assetMove));
            }

            _assetTransferArguments = a;
            _assetTransferSourceGuid = source.guid;
            _assetTransferCancellation = new CancellationTokenSource();
            _assetTransfer = Kind == "asset_copy"
                ? UPilotAssetService.CopyAssetAsync(a.sourcePath, a.destinationPath, _assetTransferCancellation.Token)
                : UPilotAssetService.MoveAssetAsync(a.sourcePath, a.destinationPath, _assetTransferCancellation.Token);
        }

        // Called only from writable main-thread lifecycle callbacks after the task has completed.
        private void ObserveAssetTransfer(string runId, string instanceId)
        {
            if (_assetTransferObserved) return;
            _assetTransferObserved = true;
            var actual = _assetTransfer.GetAwaiter().GetResult(); // Completion is proven by Poll/Cleanup.
            var a = _assetTransferArguments;
            if (Kind == "asset_copy")
            {
                var record = _assetCreation;
                record.created = actual.verified;
                record.assetPath = actual.destinationPath;
                record.assetGuid = actual.destinationGuid;
                record.identityRecorded = actual.verified && !string.IsNullOrEmpty(record.assetGuid);
                record.receiptJson = JsonUtility.ToJson(actual);
                SaveCreated(runId, instanceId, record);
                record.confirmed = actual.ok && actual.verified && actual.sourcePath == a.sourcePath
                    && actual.destinationPath == a.destinationPath && actual.sourceGuid == _assetTransferSourceGuid
                    && record.identityRecorded && actual.sourceGuid != actual.destinationGuid;
                SaveCreated(runId, instanceId, record);
                if (actual.status == "cancelled") throw new OperationCanceledException("The original asset copy was cancelled.");
                if (!record.confirmed) throw FlowCreatedTargets.Error("STEP_ASSET_COPY_UNVERIFIED", "The shared copy result did not confirm the requested new asset.");
            }
            else
            {
                var evidence = _assetMove;
                evidence.receiptJson = JsonUtility.ToJson(actual);
                evidence.changed = actual.changed;
                evidence.confirmed = actual.ok && actual.verified && actual.guidPreserved
                    && actual.sourcePath == a.sourcePath && actual.destinationPath == a.destinationPath
                    && actual.sourceGuid == _assetTransferSourceGuid && actual.destinationGuid == _assetTransferSourceGuid;
                SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
                if (actual.status == "cancelled") throw new OperationCanceledException("The original asset move was cancelled.");
                if (!evidence.confirmed) throw FlowCreatedTargets.Error("STEP_ASSET_MOVE_UNVERIFIED", "The shared move result did not confirm the original asset identity.");
            }
        }

        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (AcceptedExecution && !string.IsNullOrEmpty(_flowAssetResourceId)) return ObserveFlowAssetTransfer(runId, instanceId);
            if (_assetTransfer == null || !_assetTransfer.IsCompleted || !IsRunning)
                return base.Poll(runId, instanceId, contextJson, arguments);
            try
            {
                ObserveAssetTransfer(runId, instanceId);
                Succeed();
            }
            catch (OperationCanceledException)
            {
                Fail("STEP_ASSET_TRANSFER_CANCELLED", "The original asset transfer was cancelled; it will not be replayed.");
            }
            catch (FlowStepException) { throw; }
            catch (Exception ex)
            {
                throw new FlowStepException("STEP_RESOURCE_OPERATION_FAILED", Kind + " failed; the action will not be replayed.", ex);
            }
            return base.Poll(runId, instanceId, contextJson, arguments);
        }

        public override void Cancel(string runId, string instanceId, string contextJson, string arguments)
        {
            if (AcceptedExecution) return;
            _assetTransferCancellation?.Cancel();
            base.Cancel(runId, instanceId, contextJson, arguments);
        }

        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (AcceptedExecution) return ResultJson("Succeeded");
            if (_assetTransfer == null)
            {
                _assetTransferCancellation?.Dispose();
                _assetTransferCancellation = null;
                return base.Cleanup(runId, instanceId, contextJson, arguments);
            }
            if (!_assetTransfer.IsCompleted)
            {
                _assetTransferCancellation?.Cancel();
                return ResultJson("Running"); // The executor retains the original cleanup deadline.
            }
            try
            {
                // A cancellation can enter Cleanup before Poll records an already completed transfer.
                ObserveAssetTransfer(runId, instanceId);
            }
            catch (OperationCanceledException) { /* Cancellation is a normal terminal task outcome. */ }
            finally
            {
                _assetTransferCancellation?.Dispose();
                _assetTransferCancellation = null;
            }
            return base.Cleanup(runId, instanceId, contextJson, arguments);
        }

        private void DeleteAsset(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            AssetInfoPayload target;
            bool ownedFolder = false;
            if (!string.IsNullOrEmpty(a.sourceInstanceId))
            {
                var record = FlowCreatedTargets.ReadAsset(contextJson, runId, a.sourceInstanceId);
                if (record == null) { NoOp(runId, instanceId, arguments, "NoCreationIntent"); return; }
                if (!record.created) { NoOp(runId, instanceId, arguments, "NotOwned"); return; }
                string mapped = AssetDatabase.GUIDToAssetPath(record.assetGuid);
                if (!string.IsNullOrEmpty(mapped) && mapped != record.assetPath
                    && AssetDatabase.AssetPathToGUID(mapped, AssetPathToGUIDOptions.OnlyExistingAssets) == record.assetGuid)
                    throw FlowCreatedTargets.Error("STEP_ASSET_SOURCE_MOVED", "The created asset moved from its recorded path; move it back explicitly before cleanup.");
                target = UPilotAssetService.ReadStepAsset(record.assetPath, true);
                if (target == null) { NoOp(runId, instanceId, arguments, "OwnedTargetAlreadyAbsent"); return; }
                RequireGuid(target, record.assetGuid);
                ownedFolder = record.sourceStepId == "upilot.asset_create_folder";
                if (ownedFolder != AssetDatabase.IsValidFolder(target.assetPath))
                    throw FlowCreatedTargets.Error("STEP_ASSET_IDENTITY_MISMATCH", "The created asset kind changed.");
            }
            else
            {
                target = UPilotAssetService.ReadStepAsset(a.assetPath);
                RequireGuid(target, a.expectedGuid);
            }
            if (AssetDatabase.IsValidFolder(target.assetPath))
            {
                if (!ownedFolder)
                    throw FlowCreatedTargets.Error("STEP_ASSET_SCOPE_UNSUPPORTED", "Folder cleanup requires this Case's folder creation receipt.");
                UPilotAssetService.RequireEmptyStepAssetFolder(target.assetPath);
            }
            var evidence = new ThinResourceCheckpoint { arguments = arguments, intent = true,
                assetPath = target.assetPath, assetGuid = target.guid };
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            var actual = UPilotAssetService.DeleteAsset(target.assetPath);
            evidence.receiptJson = JsonUtility.ToJson(actual);
            evidence.changed = true;
            evidence.confirmed = actual.ok && actual.verified && actual.deleted
                && actual.sourcePath == target.assetPath && actual.sourceGuid == target.guid;
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (!evidence.confirmed) throw FlowCreatedTargets.Error("STEP_ASSET_DELETE_UNVERIFIED", "The shared delete result did not confirm the original asset's removal.");
        }

        private void CreateFolder(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            if (!AssetDatabase.IsValidFolder(a.parentFolder))
                throw FlowCreatedTargets.Error("STEP_FOLDER_PARENT_MISSING", "The parent folder must already exist.");
            var record = BeginCreation(runId, instanceId, contextJson, arguments);
            var result = UPilotAssetService.CreateFolder(new AssetCreateFolderPayload {
                parentFolder = a.parentFolder, newFolderName = a.newFolderName }, out bool created);
            record.created = created;
            record.assetPath = result.folderPath;
            record.assetGuid = AssetDatabase.AssetPathToGUID(record.assetPath);
            record.identityRecorded = !string.IsNullOrEmpty(record.assetGuid);
            SaveCreated(runId, instanceId, record);
            record.confirmed = record.identityRecorded && AssetDatabase.IsValidFolder(record.assetPath)
                && record.assetPath == a.parentFolder + "/" + a.newFolderName
                && AssetDatabase.GUIDToAssetPath(record.assetGuid) == record.assetPath;
            SaveCreated(runId, instanceId, record);
            if (!record.confirmed) throw FlowCreatedTargets.Error("STEP_FOLDER_CREATE_UNVERIFIED", "Folder path/GUID readback did not match.");
        }

        public FlowStepMetadata DescribeMetadata()
        {
            var properties = new XElement("properties", new XAttribute("type", "object"));
            foreach (string field in ThinResourceArguments.Fields(Kind))
                properties.Add(new XElement(field, new XAttribute("type", "object"),
                    new XElement("type", new XAttribute("type", "string"),
                        field == "target" || field == "parent" ? "object" : field == "isStatic" ? "boolean"
                            : field == "componentIndex" || field == "layer" || field == "materialIndex" ? "integer" : "string")));
            var schema = new XElement("root", new XAttribute("type", "object"),
                new XElement("type", new XAttribute("type", "string"), "object"), properties,
                new XElement("additionalProperties", new XAttribute("type", "boolean"), "false"));
            return new FlowStepMetadata {
                argumentSchema = FlowStepJsonCodec.WriteJson(schema),
                allowedModes = new[] { "edit" }, requirements = new[] { "authoritativeEditor", "writeAccess" },
                resourceClaims = new[] { Kind.StartsWith("asset_", StringComparison.Ordinal) || Kind == "prefab_create" || Kind == "material_create" ? "projectAssets" : "sceneMutation" },
                completionKind = "observedResult", recoverySupport = "unsupported",
                inputSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
                outputSchema = "{\"type\":\"object\",\"additionalProperties\":false}" };
        }
    }

    [FlowStep("upilot.scene_save", Subtitle = "保存场景", Description = "将已加载场景保存到其现有路径，并验证保存状态。")]
    public sealed class SceneSaveStep : ThinResourceStep { protected override string Kind => "scene_save"; }
    [FlowStep("upilot.object_create", Subtitle = "创建场景对象", Description = "创建一个场景对象，并持久保存其精确身份以供显式清理。")]
    public sealed class ObjectCreateStep : ThinResourceStep { protected override string Kind => "object_create"; }
    [FlowStep("upilot.object_delete", Subtitle = "删除场景对象", Description = "删除一个精确对象，或清理前序创建步骤拥有的对象。")]
    public sealed class ObjectDeleteStep : ThinResourceStep { protected override string Kind => "object_delete"; }
    [FlowStep("upilot.component_add", Subtitle = "添加组件", Description = "添加一个组件，并持久保存其实际身份以供显式清理。")]
    public sealed class ComponentAddStep : ThinResourceStep { protected override string Kind => "component_add"; }
    [FlowStep("upilot.component_remove", Subtitle = "移除组件", Description = "移除一个精确组件，或移除前序添加步骤实际拥有的组件。")]
    public sealed class ComponentRemoveStep : ThinResourceStep { protected override string Kind => "component_remove"; }
    [FlowStep("upilot.prefab_instantiate", Subtitle = "实例化预制体", Description = "实例化一个预制体，并持久保存新对象身份以供显式清理。")]
    public sealed class PrefabInstantiateStep : ThinResourceStep { protected override string Kind => "prefab_instantiate"; }
    [FlowStep("upilot.asset_create_folder", Subtitle = "创建资源文件夹", Description = "创建或观察一个精确项目文件夹，并记录其 GUID 和归属关系。")]
    public sealed class AssetCreateFolderStep : ThinResourceStep { protected override string Kind => "asset_create_folder"; }
}
