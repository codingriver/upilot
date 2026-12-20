using System;
using System.Globalization;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Flow
{
    public abstract partial class ThinResourceStep
    {
        [Serializable] private sealed class FlowResourceIntent
        {
            public string token, arguments, serviceLifetime, creationJson, assetPath, assetGuid, parentPath, parentGuid;
            public string componentId, componentType, componentRevision, scenePath, sceneGuid, shaderId, rendererId;
            public string beforeName, beforeTag, sceneHandle;
            public int beforeLayer; public bool beforeStatic;
            public FlowObjectBinding binding, parentBinding;
            public string[] materials;
        }
        private FlowResourceIntent _flowIntent;
        private GameObject _flowTarget, _flowParent;
        private Component _flowComponent;
        private UnityEngine.Object _flowAsset;
        private Shader _flowShader;
        private Renderer _flowRenderer;
        private string _flowAssetResourceId;
        private bool _flowAssetObserved, _flowAssetResultRequested;
        [Serializable] private sealed class FlowAssetResultIntent { public string resourceId, factsJson, creationJson; }
        private ThinResourceArguments _flowArguments;
        private FlowCreatedTargetRecord _flowCreation;
        private static string Wire(UnityEngine.Object value) => value == null ? "" : UPilotEntityIds.ToWireId(value).ToString(CultureInfo.InvariantCulture);
        private bool CreatesFlowTarget => Kind == "object_create" || Kind == "prefab_instantiate" || Kind == "object_duplicate"
            || Kind == "component_add" || Kind == "prefab_create" || Kind == "material_create" || Kind == "asset_create_folder" || Kind == "asset_copy";

        private void PrepareFlowResource(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            UPilotEditorAutomationService.RequireMutationAllowed();
            if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPaused)
                throw FlowCreatedTargets.Error("STEP_RESOURCE_EDIT_MODE_REQUIRED", "This operation requires stable EditMode.");
            _flowArguments = a;
            _flowIntent = new FlowResourceIntent { token = Guid.NewGuid().ToString("N"), arguments = arguments,
                serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime };
            if (Kind == "asset_copy" || Kind == "asset_move")
            {
                if (CreatesFlowTarget) { _flowCreation = BeginCreation(runId, instanceId, contextJson, arguments); _flowCreation.assetPath = a.destinationPath; SaveCreated(runId, instanceId, _flowCreation); _flowIntent.creationJson = JsonUtility.ToJson(_flowCreation); }
                else SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(new ThinResourceCheckpoint { arguments = arguments, intent = true }));
                var payload = new System.Xml.Linq.XElement("root", new System.Xml.Linq.XAttribute("type", "object"));
                void Text(string key, string value) => payload.Add(new System.Xml.Linq.XElement(key, new System.Xml.Linq.XAttribute("type", "string"), value ?? ""));
                Text("sourcePath", a.sourcePath); Text("destinationPath", a.destinationPath); Text("expectedGuid", a.expectedGuid);
                payload.Add(new System.Xml.Linq.XElement("move", new System.Xml.Linq.XAttribute("type", "boolean"), Kind == "asset_move" ? "true" : "false"));
                _flowAssetResourceId = ProposeResource(runId, instanceId, FlowNativeResourceKind.AssetTransfer, "assetTransfer", FlowStepJsonCodec.WriteJson(payload)).ResourceId;
                ProposePhase(runId, instanceId, "assetTransferAwait", "resource.assetTransfer.await", JsonUtility.ToJson(_flowIntent));
                return;
            }
            if (Kind == "asset_delete")
            {
                if (!PrepareFlowAssetDeletion(runId, instanceId, contextJson, arguments, a)) return;
            }
            else if (Kind == "scene_save")
            {
                var scene = FlowTargetService.ResolveScene(a.scenePath);
                if (!scene.isLoaded) throw new InvalidOperationException("STEP_SCENE_NOT_LOADED");
                _flowIntent.scenePath = scene.path; _flowIntent.sceneHandle = Convert.ToString((object)scene.handle, CultureInfo.InvariantCulture);
                _flowIntent.sceneGuid = AssetDatabase.AssetPathToGUID(scene.path, AssetPathToGUIDOptions.OnlyExistingAssets);
            }
            else if (Kind == "object_create" || Kind == "prefab_instantiate")
            {
                _flowParent = Parent(a); _flowIntent.parentBinding = _flowParent == null ? null : FlowTargetService.BindObject(_flowParent);
                var active = SceneManager.GetActiveScene(); _flowIntent.sceneHandle = Convert.ToString((object)active.handle, CultureInfo.InvariantCulture); _flowIntent.scenePath = active.path;
                if (Kind == "prefab_instantiate") FreezeFlowAsset(a.prefabPath, typeof(GameObject));
            }
            else if (Kind == "asset_create_folder")
            {
                FreezeFlowDestination(a.parentFolder + "/" + a.newFolderName, a.parentFolder, allowExistingFolder: true);
            }
            else if (Kind == "material_create")
            {
                FreezeFlowDestination(a.materialPath, a.materialPath.Substring(0, a.materialPath.LastIndexOf('/')));
                _flowShader = Shader.Find(a.shaderName); if (_flowShader == null) throw new InvalidOperationException("STEP_SHADER_NOT_FOUND");
                _flowIntent.shaderId = Wire(_flowShader);
            }
            else
            {
                if (Kind == "object_delete" || Kind == "component_remove")
                {
                    bool component = Kind == "component_remove";
                    if (!string.IsNullOrEmpty(a.sourceInstanceId))
                    {
                        var record = FlowCreatedTargets.Read(contextJson, runId, a.sourceInstanceId, component, true, false);
                        if (record == null) { NoOp(runId, instanceId, arguments, "NoCreationIntent"); Succeed(); return; }
                        _flowTarget = FlowCreatedTargets.ResolveObject(record, true);
                        if (_flowTarget != null && component) _flowComponent = FlowCreatedTargets.ResolveComponent(record, true);
                        if (_flowTarget == null || component && _flowComponent == null)
                        { NoOp(runId, instanceId, arguments, "OwnedTargetAlreadyAbsent"); Succeed(); return; }
                    }
                    else
                    {
                        _flowTarget = FlowTargetService.ResolveObject(a.target);
                        if (component) _flowComponent = FlowTargetService.ResolveComponent(_flowTarget, a.componentType, a.componentIndex);
                        if (component && _flowComponent == null) throw new InvalidOperationException("STEP_COMPONENT_NOT_FOUND");
                    }
                    if (_flowComponent is Transform) throw new FormatException("Transform cannot be removed.");
                    _flowIntent.componentId = Wire(_flowComponent);
                }
                else _flowTarget = Target(runId, contextJson, a);
                _flowIntent.binding = FlowTargetService.BindObject(_flowTarget);
                _flowIntent.beforeName = _flowTarget.name; _flowIntent.beforeTag = _flowTarget.tag;
                _flowIntent.beforeLayer = _flowTarget.layer; _flowIntent.beforeStatic = _flowTarget.isStatic;
                if (Kind == "component_add")
                {
                    var type = UPilotComponentService.ResolveComponentType(a.componentType);
                    if (type == null || type.FullName != a.componentType || type.IsAbstract || type.IsGenericType || typeof(Transform).IsAssignableFrom(type))
                        throw new ArgumentException("An exact concrete addable component type is required.");
                    _flowIntent.componentType = type.AssemblyQualifiedName; _flowIntent.componentRevision = type.Module.ModuleVersionId.ToString("D");
                }
                if (Kind == "object_modify" && a.tag != null && !UnityEditorInternal.InternalEditorUtility.tags.Contains(a.tag))
                    throw new ArgumentException("The requested tag does not exist.");
                if (Kind == "prefab_create")
                {
                    FreezeFlowDestination(a.prefabPath, a.prefabPath.Substring(0, a.prefabPath.LastIndexOf('/')));
                    foreach (var child in _flowTarget.GetComponentsInChildren<Transform>(true))
                        if (PrefabUtility.IsPartOfPrefabInstance(child.gameObject) || PrefabUtility.GetPrefabAssetType(child.gameObject) != PrefabAssetType.NotAPrefab)
                            throw new ArgumentException("Only ordinary scene objects without prefab instances can be saved.");
                }
                if (Kind == "material_assign")
                {
                    FreezeFlowAsset(a.materialPath, typeof(Material));
                    var renderers = _flowTarget.GetComponents<Renderer>();
                    if (renderers.Length != 1 || a.materialIndex < 0 || a.materialIndex >= renderers[0].sharedMaterials.Length)
                        throw new ArgumentException("One exact Renderer and an existing material slot are required.");
                    _flowRenderer = renderers[0]; _flowIntent.rendererId = Wire(_flowRenderer);
                    _flowIntent.materials = _flowRenderer.sharedMaterials.Select(Wire).ToArray();
                }
            }
            if (CreatesFlowTarget)
            {
                _flowCreation = BeginCreation(runId, instanceId, contextJson, arguments);
                if (Kind == "prefab_create" || Kind == "material_create" || Kind == "asset_create_folder") _flowCreation.assetPath = _flowIntent.assetPath;
                SaveCreated(runId, instanceId, _flowCreation); _flowIntent.creationJson = JsonUtility.ToJson(_flowCreation);
            }
            else SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(new ThinResourceCheckpoint { arguments = arguments, intent = true,
                binding = _flowIntent.binding, componentId = _flowIntent.componentId, assetPath = _flowIntent.assetPath, assetGuid = _flowIntent.assetGuid }));
            ProposePhase(runId, instanceId, "mutate", "resource." + Kind, JsonUtility.ToJson(_flowIntent));
        }
        private void FreezeFlowAsset(string path, Type expectedType)
        {
            _flowAsset = AssetDatabase.LoadMainAssetAtPath(path);
            if (_flowAsset == null || !expectedType.IsInstanceOfType(_flowAsset)) throw new InvalidOperationException("STEP_RESOURCE_ASSET_MISSING");
            _flowIntent.assetPath = path; _flowIntent.assetGuid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
        }
        private void FreezeFlowDestination(string path, string parent, bool allowExistingFolder = false)
        {
            if (!AssetDatabase.IsValidFolder(parent)) throw new InvalidOperationException("STEP_RESOURCE_DESTINATION_NOT_FREE");
            if (UPilotAssetService.ReadStepAsset(path, true) != null)
            {
                if (!allowExistingFolder || !AssetDatabase.IsValidFolder(path)) throw new InvalidOperationException("STEP_RESOURCE_DESTINATION_NOT_FREE");
                // Idempotent creation observes this exact folder, but never acquires ownership of it.
                FreezeFlowAsset(path, typeof(DefaultAsset));
            }
            _flowIntent.assetPath = path; _flowIntent.parentPath = parent;
            _flowIntent.parentGuid = AssetDatabase.AssetPathToGUID(parent, AssetPathToGUIDOptions.OnlyExistingAssets);
        }
        private bool PrepareFlowAssetDeletion(string runId, string instanceId, string contextJson, string arguments, ThinResourceArguments a)
        {
            bool folder = false; AssetInfoPayload target;
            if (!string.IsNullOrEmpty(a.sourceInstanceId))
            {
                var record = FlowCreatedTargets.ReadAsset(contextJson, runId, a.sourceInstanceId);
                if (record == null || !record.created) { NoOp(runId, instanceId, arguments, record == null ? "NoCreationIntent" : "NotOwned"); Succeed(); return false; }
                string mapped = AssetDatabase.GUIDToAssetPath(record.assetGuid);
                if (!string.IsNullOrEmpty(mapped) && mapped != record.assetPath) throw new InvalidOperationException("STEP_ASSET_SOURCE_MOVED");
                target = UPilotAssetService.ReadStepAsset(record.assetPath, true);
                if (target == null) { NoOp(runId, instanceId, arguments, "OwnedTargetAlreadyAbsent"); Succeed(); return false; }
                RequireGuid(target, record.assetGuid); folder = record.sourceStepId == "upilot.asset_create_folder";
                if (folder != AssetDatabase.IsValidFolder(target.assetPath)) throw new InvalidOperationException("STEP_ASSET_IDENTITY_MISMATCH");
            }
            else { target = UPilotAssetService.ReadStepAsset(a.assetPath); RequireGuid(target, a.expectedGuid); }
            if (AssetDatabase.IsValidFolder(target.assetPath))
            { if (!folder) throw new InvalidOperationException("STEP_ASSET_SCOPE_UNSUPPORTED"); UPilotAssetService.RequireEmptyStepAssetFolder(target.assetPath); }
            _flowIntent.assetPath = target.assetPath; _flowIntent.assetGuid = target.guid;
            _flowAsset = AssetDatabase.LoadMainAssetAtPath(target.assetPath); return true;
        }
        private void RequireFlowResourceIdentity(FlowCommittedPhase phase, FlowResourceIntent intent)
        {
            RequireOriginalNativeContinuation(phase, intent.serviceLifetime);
            if (intent.token != _flowIntent?.token || intent.arguments != phase.Arguments) throw new InvalidOperationException("STEP_RESOURCE_ORIGINAL_BINDING_MISSING");
            if (intent.binding != null && (_flowTarget == null || FlowTargetService.ResolveObject(new FlowObjectSelector { instanceId = intent.binding.instanceId }, intent.binding) != _flowTarget))
                throw new InvalidOperationException("STEP_RESOURCE_TARGET_STALE");
            if (intent.parentBinding != null && (_flowParent == null || FlowTargetService.ResolveObject(new FlowObjectSelector { instanceId = intent.parentBinding.instanceId }, intent.parentBinding) != _flowParent))
                throw new InvalidOperationException("STEP_RESOURCE_PARENT_STALE");
            if (!string.IsNullOrEmpty(intent.componentId) && (_flowComponent == null || Wire(_flowComponent) != intent.componentId || _flowComponent.gameObject != _flowTarget))
                throw new InvalidOperationException("STEP_RESOURCE_COMPONENT_STALE");
            if (!string.IsNullOrEmpty(intent.assetGuid) && (AssetDatabase.AssetPathToGUID(intent.assetPath, AssetPathToGUIDOptions.OnlyExistingAssets) != intent.assetGuid
                || AssetDatabase.GUIDToAssetPath(intent.assetGuid) != intent.assetPath || _flowAsset == null || AssetDatabase.LoadMainAssetAtPath(intent.assetPath) != _flowAsset))
                throw new InvalidOperationException("STEP_RESOURCE_ASSET_STALE");
            if (Kind == "asset_create_folder" && string.IsNullOrEmpty(intent.assetGuid) && AssetDatabase.IsValidFolder(intent.assetPath))
                throw new InvalidOperationException("STEP_RESOURCE_DESTINATION_NOT_FREE");
            if (!string.IsNullOrEmpty(intent.parentPath) && AssetDatabase.AssetPathToGUID(intent.parentPath, AssetPathToGUIDOptions.OnlyExistingAssets) != intent.parentGuid)
                throw new InvalidOperationException("STEP_RESOURCE_FOLDER_STALE");
            if (Kind == "object_create" || Kind == "prefab_instantiate")
                if (Convert.ToString((object)SceneManager.GetActiveScene().handle, CultureInfo.InvariantCulture) != intent.sceneHandle) throw new InvalidOperationException("STEP_RESOURCE_ACTIVE_SCENE_CHANGED");
            if (!string.IsNullOrEmpty(intent.rendererId) && (_flowRenderer == null || Wire(_flowRenderer) != intent.rendererId
                || _flowTarget.GetComponents<Renderer>().Length != 1 || _flowTarget.GetComponent<Renderer>() != _flowRenderer))
                throw new InvalidOperationException("STEP_RESOURCE_RENDERER_STALE");
            if (!string.IsNullOrEmpty(intent.shaderId) && (_flowShader == null || Wire(_flowShader) != intent.shaderId || Shader.Find(_flowArguments.shaderName) != _flowShader))
                throw new InvalidOperationException("STEP_RESOURCE_SHADER_STALE");
        }
        // Occurrence IDs contain '/'. Shared state uses JSON property names, not XML element names.
        private static void RequireCreationIntent(FlowCommittedPhase phase, string expected)
        {
            var shared = FlowStepJsonCodec.ParseObject(phase.ContextJson).Element("shared");
            var accepted = shared == null ? null : FlowSchemaApi.Property(shared, FlowCreatedTargets.Key(phase.InstanceId));
            if (accepted == null || JsonUtility.ToJson(JsonUtility.FromJson<FlowCreatedTargetRecord>(FlowCapabilityJson.Json(accepted))) != expected)
                throw new InvalidOperationException("STEP_RESOURCE_CREATION_INTENT_MISMATCH");
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase.Operation == "resource.assetTransfer.await")
            {
                RequirePhase(phase, "resource.assetTransfer.await");
                if (_flowIntent == null || JsonUtility.ToJson(_flowIntent) != phase.PayloadJson || string.IsNullOrEmpty(_flowAssetResourceId))
                    throw new InvalidOperationException("STEP_RESOURCE_ORIGINAL_BINDING_MISSING");
                return; // The accepted resource result is consumed only by a later committed phase.
            }
            if (phase.Operation == "resource.assetTransfer.result") { CommitFlowAssetResult(phase); return; }
            RequirePhase(phase, "resource." + Kind);
            // JsonUtility.FromJson can manufacture an empty binding for a null serializable child.
            // Authenticate the committed payload first, then revalidate the original optional bindings and live targets.
            var intent = _flowIntent;
            if (intent == null || _flowArguments == null || JsonUtility.ToJson(intent) != phase.PayloadJson)
                throw new InvalidOperationException("STEP_RESOURCE_ORIGINAL_BINDING_MISSING");
            Action guard = () => RequireFlowResourceIdentity(phase, intent); guard(); var a = _flowArguments;
            Action continuationGuard = () => RequireOriginalNativeContinuation(phase, intent.serviceLifetime);
            void RecordCreatedIdentity(UnityEngine.Object created)
            {
                if (_flowCreation == null || created == null) return;
                _flowCreation.created = true; _flowCreation.instanceId = Wire(created); SaveCreated(phase.RunId, phase.InstanceId, _flowCreation);
            }
            if (CreatesFlowTarget)
            {
                RequireCreationIntent(phase, intent.creationJson);
                _flowCreation = JsonUtility.FromJson<FlowCreatedTargetRecord>(intent.creationJson);
            }
            var evidence = new ThinResourceCheckpoint { arguments = intent.arguments, intent = true, binding = intent.binding,
                componentId = intent.componentId, assetPath = intent.assetPath, assetGuid = intent.assetGuid };
            if (Kind == "object_create" || Kind == "prefab_instantiate" || Kind == "object_duplicate" || Kind == "component_add")
            {
                GameObject go; Component component = null;
                if (Kind == "object_create")
                    go = UPilotGameObjectService.CreateGameObjectCommitted(new GameObjectCreatePayload { name = a.name, primitiveType = a.primitiveType, parentId = UPilotEntityIds.ToWireId(_flowParent) }, true, guard, RecordCreatedIdentity);
                else if (Kind == "prefab_instantiate")
                    go = UPilotPrefabService.InstantiatePrefabCommitted(new PrefabInstantiatePayload { prefabPath = a.prefabPath, parentId = UPilotEntityIds.ToWireId(_flowParent) }, true, guard, RecordCreatedIdentity);
                else if (Kind == "object_duplicate") go = UPilotGameObjectService.DuplicateGameObjectCommitted(UPilotEntityIds.ToWireId(_flowTarget), true, null, guard, RecordCreatedIdentity);
                else
                {
                    var type = UPilotComponentService.ResolveComponentType(a.componentType);
                    if (type.AssemblyQualifiedName != intent.componentType || type.Module.ModuleVersionId.ToString("D") != intent.componentRevision) throw new InvalidOperationException("STEP_RESOURCE_COMPONENT_TYPE_CHANGED");
                    component = UPilotComponentService.AddComponentCommitted(new ComponentAddPayload { gameObjectId = UPilotEntityIds.ToWireId(_flowTarget), componentType = a.componentType }, true, guard); go = _flowTarget;
                }
                RecordObject(phase.RunId, phase.InstanceId, _flowCreation, go, component);
                _flowCreation.confirmed = go != null && (component == null || component.gameObject == go)
                    && (Kind != "object_create" || go.name == a.name)
                    && (Kind != "prefab_instantiate" || PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go) == a.prefabPath);
                SaveCreated(phase.RunId, phase.InstanceId, _flowCreation);
                if (!_flowCreation.confirmed) throw new InvalidOperationException("STEP_CREATED_UNVERIFIED");
            }
            else if (Kind == "prefab_create" || Kind == "material_create")
            {
                UnityEngine.Object asset = Kind == "prefab_create"
                    ? UPilotPrefabService.CreatePrefabCommitted(new PrefabCreatePayload { sourceGameObjectId = UPilotEntityIds.ToWireId(_flowTarget), prefabPath = intent.assetPath }, true, null, guard, RecordCreatedIdentity)
                    : UPilotMaterialService.CreateMaterialCommitted(new MaterialCreatePayload { materialPath = intent.assetPath, shaderName = a.shaderName }, true, null, guard, RecordCreatedIdentity);
                _flowCreation.created = asset != null; _flowCreation.instanceId = Wire(asset); _flowCreation.assetPath = AssetDatabase.GetAssetPath(asset);
                _flowCreation.assetGuid = AssetDatabase.AssetPathToGUID(_flowCreation.assetPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                _flowCreation.identityRecorded = !string.IsNullOrEmpty(_flowCreation.assetGuid);
                _flowCreation.confirmed = _flowCreation.identityRecorded && _flowCreation.assetPath == intent.assetPath && AssetDatabase.LoadMainAssetAtPath(intent.assetPath) == asset;
                SaveCreated(phase.RunId, phase.InstanceId, _flowCreation); if (!_flowCreation.confirmed) throw new InvalidOperationException("STEP_CREATED_UNVERIFIED");
            }
            else if (Kind == "asset_create_folder")
            {
                var actual = UPilotAssetService.CreateFolderCommitted(new AssetCreateFolderPayload { parentFolder = a.parentFolder, newFolderName = a.newFolderName }, out bool created, guard);
                _flowCreation.created = created; _flowCreation.assetPath = actual.folderPath;
                _flowCreation.assetGuid = AssetDatabase.AssetPathToGUID(actual.folderPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                _flowCreation.identityRecorded = !string.IsNullOrEmpty(_flowCreation.assetGuid);
                _flowCreation.confirmed = _flowCreation.identityRecorded && actual.folderPath == intent.assetPath
                    && AssetDatabase.IsValidFolder(actual.folderPath) && AssetDatabase.GUIDToAssetPath(_flowCreation.assetGuid) == actual.folderPath
                    && (created ? string.IsNullOrEmpty(intent.assetGuid) : _flowCreation.assetGuid == intent.assetGuid);
                SaveCreated(phase.RunId, phase.InstanceId, _flowCreation); if (!_flowCreation.confirmed) throw new InvalidOperationException("STEP_FOLDER_CREATE_UNVERIFIED");
            }
            else
            {
                if (Kind == "object_modify")
                {
                    if (_flowTarget.name != intent.beforeName || _flowTarget.tag != intent.beforeTag || _flowTarget.layer != intent.beforeLayer || _flowTarget.isStatic != intent.beforeStatic)
                        throw new InvalidOperationException("STEP_RESOURCE_BASELINE_CHANGED");
                    var actual = UPilotGameObjectService.ModifyGameObjectCommitted(new GameObjectModifyPayload { instanceId = UPilotEntityIds.ToWireId(_flowTarget), name = a.name, tag = a.tag, layer = a.layer, isStatic = a.isStatic }, true, guard);
                    evidence.receiptJson = JsonUtility.ToJson(actual); evidence.confirmed = actual != null; evidence.changed = true;
                }
                else if (Kind == "material_assign")
                {
                    if (_flowRenderer == null || Wire(_flowRenderer) != intent.rendererId || !_flowRenderer.sharedMaterials.Select(Wire).SequenceEqual(intent.materials)) throw new InvalidOperationException("STEP_RESOURCE_MATERIAL_BASELINE_CHANGED");
                    var actual = UPilotMaterialService.AssignMaterialCommitted(new MaterialAssignPayload { targetGameObjectId = UPilotEntityIds.ToWireId(_flowTarget), materialPath = a.materialPath, materialIndex = a.materialIndex }, true, guard);
                    evidence.receiptJson = JsonUtility.ToJson(actual); evidence.confirmed = actual.verified; evidence.changed = actual.changed;
                }
                else if (Kind == "object_delete")
                {
                    var actual = UPilotGameObjectService.DeleteGameObjectCommitted(UPilotEntityIds.ToWireId(_flowTarget), out _, guard, continuationGuard);
                    evidence.receiptJson = JsonUtility.ToJson(actual); evidence.confirmed = actual.businessEffectVerified && !actual.afterExists; evidence.changed = true;
                }
                else if (Kind == "component_remove")
                {
                    evidence.receiptJson = JsonUtility.ToJson(UPilotComponentService.RemoveComponentCommitted(_flowComponent, guard, continuationGuard));
                    evidence.confirmed = UPilotEntityIds.ObjectFromWireId(ulong.Parse(intent.componentId, CultureInfo.InvariantCulture)) == null; evidence.changed = true;
                }
                else if (Kind == "scene_save")
                {
                    var scene = SceneManager.GetSceneByPath(intent.scenePath);
                    if (Convert.ToString((object)scene.handle, CultureInfo.InvariantCulture) != intent.sceneHandle || !scene.isLoaded || AssetDatabase.AssetPathToGUID(intent.scenePath, AssetPathToGUIDOptions.OnlyExistingAssets) != intent.sceneGuid) throw new InvalidOperationException("STEP_RESOURCE_SCENE_STALE");
                    var actual = UPilotSceneService.SaveSceneCommitted(intent.scenePath, guard);
                    evidence.receiptJson = JsonUtility.ToJson(actual); evidence.confirmed = actual.isLoaded && !actual.isDirty && actual.scenePath == intent.scenePath; evidence.changed = true;
                }
                else if (Kind == "asset_delete")
                {
                    if (AssetDatabase.IsValidFolder(intent.assetPath)) UPilotAssetService.RequireEmptyStepAssetFolder(intent.assetPath);
                    var actual = UPilotAssetService.DeleteAssetCommitted(intent.assetPath, null, guard);
                    evidence.receiptJson = JsonUtility.ToJson(actual); evidence.confirmed = actual.ok && actual.verified && actual.deleted && actual.sourceGuid == intent.assetGuid; evidence.changed = true;
                }
                else throw new InvalidOperationException("STEP_RESOURCE_OPERATION_UNSUPPORTED");
                SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(evidence));
                if (!evidence.confirmed) throw new InvalidOperationException("STEP_RESOURCE_RESULT_UNVERIFIED");
            }
            Succeed();
        }
        private string ObserveFlowAssetTransfer(string runId, string instanceId)
        {
            if (_flowAssetObserved) return ResultJson("Succeeded");
            var observation = ObserveResource(runId, instanceId, _flowAssetResourceId);
            if (observation != null && !string.IsNullOrEmpty(observation.ErrorCode))
                throw new FlowStepException(observation.ErrorCode, "The original asset transfer is unverified; it will not be replayed.");
            return ResultJson("Running"); // Poll never writes a checkpoint or proposes the result phase.
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (string.IsNullOrEmpty(_flowAssetResourceId) || _flowAssetObserved || _flowAssetResultRequested) return;
            var previous = continuation.PreviousPhase;
            if (previous?.Operation != "resource.assetTransfer.await") throw new InvalidOperationException("FLOW_PHASE_PREDECESSOR_MISMATCH");
            var observation = ObserveResource(previous.RunId, previous.InstanceId, _flowAssetResourceId);
            if (observation == null || !observation.Terminal || !observation.Verified || !string.IsNullOrEmpty(observation.ErrorCode)) return;
            var intent = new FlowAssetResultIntent { resourceId = _flowAssetResourceId, factsJson = observation.FactsJson, creationJson = _flowIntent.creationJson };
            _flowAssetResultRequested = true;
            ProposePhase(previous.RunId, previous.InstanceId, "assetTransferResult", "resource.assetTransfer.result", JsonUtility.ToJson(intent), predecessorTicketId: previous.TicketId);
        }
        private void CommitFlowAssetResult(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "resource.assetTransfer.result");
            if (_flowIntent == null || _flowIntent.arguments != phase.Arguments || _flowArguments == null)
                throw new InvalidOperationException("STEP_RESOURCE_ORIGINAL_BINDING_MISSING");
            var intent = JsonUtility.FromJson<FlowAssetResultIntent>(phase.PayloadJson);
            var observation = ObserveResource(phase.RunId, phase.InstanceId, _flowAssetResourceId);
            if (intent == null || intent.resourceId != _flowAssetResourceId || observation == null || !observation.Terminal || !observation.Verified
                || !string.IsNullOrEmpty(observation.ErrorCode) || observation.FactsJson != intent.factsJson)
                throw new InvalidOperationException("STEP_ASSET_TRANSFER_ACCEPTED_RESULT_CHANGED");
            var facts = FlowStepJsonCodec.ParseObject(intent.factsJson);
            string receipt = FlowCapabilityJson.String(facts, "assetTransferJson", required: true);
            var frozen = JsonUtility.FromJson<UPilotAssetTransferService.FrozenFlowTransfer>(receipt);
            if (frozen == null || !frozen.verified || frozen.move != (Kind == "asset_move") || frozen.sourcePath != _flowArguments.sourcePath || frozen.destinationPath != _flowArguments.destinationPath)
                throw new InvalidOperationException("STEP_ASSET_TRANSFER_RESULT_IDENTITY_MISMATCH");
            if (Kind == "asset_copy")
            {
                RequireCreationIntent(phase, intent.creationJson);
                _flowCreation = JsonUtility.FromJson<FlowCreatedTargetRecord>(intent.creationJson);
                _flowCreation.created = _flowCreation.identityRecorded = _flowCreation.confirmed = true;
                _flowCreation.assetPath = frozen.destinationPath; _flowCreation.assetGuid = frozen.destinationGuid; _flowCreation.receiptJson = receipt;
                SaveCreated(phase.RunId, phase.InstanceId, _flowCreation);
            }
            else SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new ThinResourceCheckpoint { arguments = _flowIntent.arguments, intent = true,
                assetPath = frozen.destinationPath, assetGuid = frozen.destinationGuid, confirmed = true, changed = true, receiptJson = receipt }));
            _flowAssetObserved = true; Succeed();
        }
    }
}
