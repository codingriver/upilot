using CodingRiver.UPilot.Flow;
using System;
using System.Linq;
using System.Xml.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    internal sealed class FlowMutationRecord
    {
        public string runId, ownerInstanceId, kind, componentId, componentType, propertyPath;
        public FlowObjectSelector selector;
        public FlowObjectBinding binding;
        public FlowValue before, requested, observed;
        public bool intent, confirmed, restoreIntent, restored;
    }

    [Serializable]
    internal sealed class FlowConditionObservation
    {
        public long observedAtUtcMs;
        public string kind, condition, op, reason, arguments, componentId;
        public string scenePath, sceneHandle, assetPath, assetGuid, localFileId;
        public double tolerance;
        public bool present, matched;
        public FlowValue actual, expected;
        public FlowObjectBinding binding;
    }

    [Serializable] internal sealed class FlowMutationPhaseIntent
    {
        public string key, recordJson, serviceLifetime;
        public bool restoring;
    }

    /// <summary>Semantic adapters use the existing executor; no asynchronous work or private scheduler.</summary>
    public abstract class FlowCapabilityStep : FlowPhasedStepBase, IFlowStepMetadataProvider, IFlowPhaseContinuationStep
    {
        protected abstract string Kind { get; }
        private FlowCapabilityArguments _arguments;
        private FlowObjectBinding _binding;
        private string _componentId;
        private string _assetGuid, _assetLocalFileId;
        private string _lastObservation;
        private string _effectiveArguments;
        private bool Setter => Kind == "object_set_active" || Kind == "component_set";
        private string ObservationKind => FlowCapabilityArguments.ObservationKind(Kind);
        private bool IsWait => Kind == "object_wait" || Kind == "component_wait" || Kind == "asset_wait";

        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try
            {
                var a = FlowCapabilityArguments.Parse(arguments, Kind);
                if (!string.IsNullOrEmpty(a.sourceInstanceId))
                    FlowCreatedTargets.ValidateSource(a.sourceInstanceId, instanceId, contextJson, ObservationKind == "component_assert");
                if (Setter) ValidateRestorePlan(instanceId, contextJson, a);
                return ValidationOk();
            }
            catch (FormatException ex) { return ValidationError("STEP_CAPABILITY_ARGUMENT_INVALID", ex.Message); }
        }

        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            arguments = MergeBoundArguments(arguments, ReadInputsJson(contextJson), Setter, FlowCapabilityArguments.Fields(Kind));
            _arguments = FlowCapabilityArguments.Parse(arguments, Kind);
            if (!string.IsNullOrEmpty(_arguments.sourceInstanceId))
            {
                var created = FlowCreatedTargets.Read(contextJson, runId, _arguments.sourceInstanceId,
                    ObservationKind == "component_assert", requireConfirmed: false);
                _arguments.target = created.selector;
                _binding = created.binding;
                if (ObservationKind == "component_assert")
                {
                    _arguments.componentType = created.componentType;
                    _componentId = created.componentId;
                }
            }
            _effectiveArguments = arguments;
            if (Setter) Mutate(runId, instanceId, contextJson);
            else Observe(runId, instanceId);
            if (AcceptedExecution && IsRunning && IsWait) ProposePhase(runId, instanceId, "observe0", "capability.observe");
        }
        // Explicit JSON-string dataflow for semantic values whose actual type depends on the
        // selected condition/property. The compiler still requires a concrete string schema.
        internal static string MergeBoundArguments(string arguments, string inputsJson, bool setter, string[] allowedFields)
        {
            string field = setter ? "value" : "expected", encoded = field + "Json";
            var inputs = FlowCapabilityJson.Object(inputsJson, field, encoded);
            if (!inputs.HasElements) return arguments;
            if (inputs.Elements().Count() != 1) throw new FormatException("Only one semantic value binding is allowed.");
            var merged = FlowCapabilityJson.Object(arguments, allowedFields);
            if (setter && FlowCapabilityJson.String(merged, "action", "set") == "restore")
                throw new FormatException("Restoration consumes its durable baseline, not a bound value.");
            var value = inputs.Element(encoded);
            if (value != null)
            {
                FlowStepJsonCodec.RequireType(value, "string");
                FlowStepJsonCodec.ValidateArtifactJson(value.Value);
                value = FlowStepJsonCodec.ParseJson(value.Value);
            }
            else value = inputs.Element(field);
            FlowStepJsonCodec.SetProperty(merged, field, new XElement(value));
            return FlowStepJsonCodec.WriteJson(merged);
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution && IsRunning && IsWait) Observe(runId, instanceId);
            return base.Poll(runId, instanceId, contextJson, arguments);
        }

        private void Observe(string runId, string instanceId)
        {
            var a = _arguments;
            FlowValue actual;
            bool present = true;
            string scenePath = null, sceneHandle = null, assetPath = null, assetGuid = null, localFileId = null;
            if (Kind == "scene_assert")
            {
                var scene = FlowTargetService.ResolveScene(a.scenePath, a.sceneGuid, a.sceneHandle, true);
                present = scene.IsValid();
                if (present) { scenePath = scene.path; sceneHandle = FlowTargetService.SceneId(scene); }
                actual = a.condition switch
                {
                    "exists" => FlowValue.Boolean(present),
                    "loaded" => FlowValue.Boolean(present && scene.isLoaded),
                    "active" => FlowValue.Boolean(present && UnityEngine.SceneManagement.SceneManager.GetActiveScene() == scene),
                    "dirty" => FlowValue.Boolean(present && scene.isDirty),
                    "rootCount" => FlowValue.Integer(present && scene.isLoaded ? scene.rootCount : 0),
                    _ => throw new FormatException("Unsupported scene condition.")
                };
            }
            else if (ObservationKind == "asset_assert")
            {
                // Only a wait needs a cross-observation binding. Preserve the original assertion selector contract.
                var asset = Kind == "asset_wait" ? ResolveWaitAsset(a)
                    : FlowPropertyService.ResolveAsset(a.assetPath, a.assetGuid, a.localFileId, true);
                present = asset != null;
                assetGuid = _assetGuid; localFileId = _assetLocalFileId;
                if (present)
                {
                    assetPath = AssetDatabase.GetAssetPath(asset);
                    if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(asset, out assetGuid, out long fileId))
                        throw FlowTargetService.Error("STEP_ASSET_IDENTITY_UNKNOWN", "The observed asset identity could not be confirmed.");
                    localFileId = fileId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (Kind == "asset_wait")
                    {
                        if (_assetGuid == null && !string.IsNullOrEmpty(a.assetGuid)
                            && !string.Equals(a.assetGuid, assetGuid, StringComparison.OrdinalIgnoreCase))
                            throw FlowTargetService.Error("STEP_TARGET_IDENTITY_MISMATCH", "The observed asset does not match the requested GUID.");
                        if (_assetGuid != null && (_assetGuid != assetGuid || _assetLocalFileId != localFileId))
                            throw FlowTargetService.Error("STEP_TARGET_STALE", "The bound asset identity changed.");
                        _assetGuid = assetGuid; _assetLocalFileId = localFileId;
                    }
                }
                actual = a.condition == "exists" ? FlowValue.Boolean(present) : !present ? null
                    : a.condition == "type" ? FlowValue.String(asset.GetType().FullName)
                    : a.condition == "guid" ? FlowValue.String(AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(asset)))
                    : FlowPropertyService.Read(asset, a.propertyPath);
            }
            else
            {
                var go = FlowTargetService.ResolveObject(a.target, _binding, true);
                present = go != null;
                if (present && _binding == null) _binding = FlowTargetService.BindObject(go);
                if (ObservationKind == "component_assert")
                {
                    var component = present ? ResolveBoundComponent(go, a) : null;
                    present = component != null;
                    actual = a.condition == "exists" ? FlowValue.Boolean(present) : !present ? null
                        : a.condition == "enabled" ? FlowValue.Boolean(ComponentEnabled(component))
                        : FlowPropertyService.Read(component, a.propertyPath);
                }
                else actual = a.condition == "exists" ? FlowValue.Boolean(present) : !present ? null : a.condition switch
                {
                    "activeSelf" => FlowValue.Boolean(go.activeSelf),
                    "activeInHierarchy" => FlowValue.Boolean(go.activeInHierarchy),
                    "name" => FlowValue.String(go.name), "tag" => FlowValue.String(go.tag),
                    "layer" => FlowValue.Integer(go.layer), _ => throw new FormatException("Unsupported object condition.")
                };
            }
            bool matched = actual != null && (present || a.condition == "exists" || Kind == "scene_assert" && a.condition == "loaded")
                && FlowValueComparer.Matches(actual, a.value, a.op, a.tolerance);
            var facts = new FlowConditionObservation
            {
                kind = Kind, condition = a.condition, op = a.op, tolerance = a.tolerance,
                arguments = _effectiveArguments, actual = actual, expected = a.value, present = present, matched = matched,
                reason = matched ? "Matched" : !present ? "ConfirmedMissing" : "ConditionMismatch",
                binding = _binding, componentId = _componentId, scenePath = scenePath, sceneHandle = sceneHandle,
                assetPath = assetPath, assetGuid = assetGuid, localFileId = localFileId,
            };
            string semanticObservation = JsonUtility.ToJson(facts);
            if (_lastObservation != semanticObservation)
            {
                facts.observedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(facts));
                _lastObservation = semanticObservation;
            }
            // A fixed timestamp describes the persisted observation, not each unchanged poll.
            facts.observedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string observation = JsonUtility.ToJson(facts);
            if (matched)
            {
                PublishOutput(runId, instanceId, "value", actual.valueJson);
                PublishOutput(runId, instanceId, "valueJson", FlowValue.String(actual.valueJson).valueJson);
                PublishOutput(runId, instanceId, "matched", "true");
                if (_binding != null) PublishOutput(runId, instanceId, "targetIdentity", JsonUtility.ToJson(_binding));
                Succeed();
            }
            else if (!IsWait) Fail("STEP_ASSERTION_FAILED", "The observed " + a.condition + " did not match the expected value.", observation);
        }

        private Object ResolveWaitAsset(FlowCapabilityArguments arguments)
        {
            string guid = _assetGuid ?? arguments.assetGuid;
            if (string.IsNullOrEmpty(guid))
                return FlowPropertyService.ResolveAsset(arguments.assetPath, null, arguments.localFileId, true);
            string path = AssetDatabase.GUIDToAssetPath(guid);
            // Unity retains deleted GUID/path mappings. A current replacement can have the same local file ID,
            // so prove the live reverse mapping before loading any object through that remembered path.
            string existingGuid = string.IsNullOrEmpty(path) ? ""
                : AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
            bool matchesGuid = string.Equals(existingGuid, guid, StringComparison.OrdinalIgnoreCase);
            if (_assetGuid == null && !string.IsNullOrEmpty(arguments.assetPath)
                && (arguments.assetPath != path || !matchesGuid))
                throw FlowTargetService.Error("STEP_TARGET_IDENTITY_MISMATCH", "assetPath and assetGuid do not identify the same existing asset.");
            if (string.IsNullOrEmpty(path) || !matchesGuid) return null;
            return FlowPropertyService.ResolveAsset(path, guid, _assetLocalFileId ?? arguments.localFileId, true);
        }

        private Component ResolveBoundComponent(GameObject go, FlowCapabilityArguments a)
        {
            if (_componentId != null)
            {
                var result = UPilotEntityIds.ObjectFromWireId(ulong.Parse(_componentId)) as Component;
                if (result == null) return null;
                if (result.gameObject != go || result.GetType().FullName != a.componentType)
                    throw FlowTargetService.Error("STEP_TARGET_STALE", "The component identity changed.");
                return result;
            }
            var component = FlowTargetService.ResolveComponent(go, a.componentType, a.componentIndex);
            if (component != null) _componentId = UPilotEntityIds.ToWireId(component).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return component;
        }
        private static bool ComponentEnabled(Component component) => component switch
        {
            Behaviour b => b.enabled, Renderer r => r.enabled, Collider c => c.enabled,
            _ => throw FlowTargetService.Error("STEP_CONDITION_UNSUPPORTED", "This component has no supported enabled state.")
        };

        private void Mutate(string runId, string instanceId, string contextJson)
        {
            var a = _arguments;
            string key = "upilot.restore." + a.restoreKey;
            var shared = FlowStepJsonCodec.ParseObject(contextJson).Element("shared");
            if (shared == null) throw new FormatException("Missing shared checkpoint context.");
            var existing = shared.Element(key);
            if (a.IsRestore)
            {
                if (existing == null)
                {
                    // Every protected mutation durably writes this key first; no key means no dispatched effect.
                    SaveCheckpoint(runId, instanceId, "{\"restored\":true,\"reason\":\"noMutationIntent\"}");
                    PublishMutationResult(runId, instanceId, null, false, true); return;
                }
                var record = JsonUtility.FromJson<FlowMutationRecord>(FlowCapabilityJson.Json(existing));
                if (record == null || record.runId != runId || record.kind != Kind || record.before == null || record.requested == null || record.binding == null)
                    throw FlowTargetService.Error("STEP_RESTORE_RECORD_INVALID", "The original typed mutation record is missing or belongs to another operation.");
                FlowValueComparer.Validate(record.before); FlowValueComparer.Validate(record.requested);
                if (!record.intent)
                {
                    // The durable pre-dispatch record proves that this setter made no mutation.
                    // Later external changes (including target destruction) are not ours to restore.
                    record.restored = true; SaveSharedValue(runId, instanceId, key, JsonUtility.ToJson(record));
                    SaveCheckpoint(runId, instanceId, "{\"restored\":true,\"reason\":\"NoMutationDispatched\"}");
                    PublishMutationResult(runId, instanceId, null, false, true); return;
                }
                UPilotEditorAutomationService.RequireMutationAllowed();
                var go = FlowTargetService.ResolveObject(record.selector, record.binding);
                Object owner = ResolveMutationOwner(go, record);
                var actual = ReadMutation(owner, record.propertyPath);
                if (FlowValueComparer.Matches(actual, record.before))
                {
                    record.restored = true; SaveSharedValue(runId, instanceId, key, JsonUtility.ToJson(record));
                    PublishMutationResult(runId, instanceId, actual, false, true); return;
                }
                if (record.restored)
                    throw FlowTargetService.Error("STEP_RESTORE_CONFLICT", "The previously restored baseline changed; restoration will not be dispatched again.");
                if (record.restoreIntent)
                    throw FlowTargetService.Error("STEP_RESTORE_OUTCOME_UNKNOWN", "A previous restoration was dispatched; its uncertain effect cannot be replayed.");
                if (!record.confirmed || !FlowValueComparer.Matches(actual, record.observed ?? record.requested))
                    throw FlowTargetService.Error("STEP_RESTORE_CONFLICT", "Current state is not the verified state produced by the original mutation; restoration was not dispatched.");
                record.restoreIntent = true; SaveSharedValue(runId, instanceId, key, JsonUtility.ToJson(record));
                if (AcceptedExecution)
                {
                    ProposePhase(runId, instanceId, "restore", "capability.restore", JsonUtility.ToJson(new FlowMutationPhaseIntent {
                        key = key, recordJson = JsonUtility.ToJson(record), restoring = true, serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime })); return;
                }
                WriteMutation(owner, record.propertyPath, record.before);
                var restored = ReadMutation(owner, record.propertyPath);
                if (!FlowValueComparer.Matches(restored, record.before))
                    throw FlowTargetService.Error("STEP_RESTORE_UNVERIFIED", "Restoration was dispatched but readback did not match the baseline.");
                record.restored = true; SaveSharedValue(runId, instanceId, key, JsonUtility.ToJson(record));
                SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(record));
                PublishMutationResult(runId, instanceId, restored, true, true); return;
            }
            if (existing != null) throw FlowTargetService.Error("STEP_RESTORE_KEY_CONFLICT", "restoreKey already belongs to an earlier mutation.");
            UPilotEditorAutomationService.RequireMutationAllowed();
            var target = FlowTargetService.ResolveObject(a.target);
            var binding = FlowTargetService.BindObject(target);
            Component component = Kind == "component_set" ? FlowTargetService.ResolveComponent(target, a.componentType, a.componentIndex) : null;
            if (Kind == "component_set" && component == null) throw FlowTargetService.Error("STEP_COMPONENT_NOT_FOUND", "The exact component is missing.");
            Object mutationOwner = Kind == "component_set" ? component : target;
            var before = ReadMutation(mutationOwner, a.propertyPath);
            if (Kind == "component_set") a.value = FlowPropertyService.PrepareValue(mutationOwner, a.propertyPath, a.value);
            bool changed = !FlowValueComparer.Matches(before, a.value);
            var saved = new FlowMutationRecord { runId = runId, ownerInstanceId = instanceId, kind = Kind,
                selector = a.target, binding = binding, componentType = a.componentType, propertyPath = a.propertyPath,
                componentId = component == null ? "" : UPilotEntityIds.ToWireId(component).ToString(System.Globalization.CultureInfo.InvariantCulture),
                before = before, requested = a.value, intent = changed };
            SaveSharedValue(runId, instanceId, key, JsonUtility.ToJson(saved));
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(saved));
            if (AcceptedExecution)
            {
                ProposePhase(runId, instanceId, "set", "capability.set", JsonUtility.ToJson(new FlowMutationPhaseIntent {
                    key = key, recordJson = JsonUtility.ToJson(saved), restoring = false, serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime })); return;
            }
            if (changed) WriteMutation(mutationOwner, a.propertyPath, a.value);
            saved.observed = ReadMutation(mutationOwner, a.propertyPath);
            saved.confirmed = FlowValueComparer.Matches(saved.observed, a.value);
            SaveSharedValue(runId, instanceId, key, JsonUtility.ToJson(saved));
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(saved));
            if (!saved.confirmed) throw FlowTargetService.Error("STEP_MUTATION_UNVERIFIED", "The operation returned but readback differs from the requested value.");
            _binding = binding;
            PublishMutationResult(runId, instanceId, saved.observed, changed, false);
        }

        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase.Operation == "capability.observe")
            {
                RequirePhase(phase, "capability.observe");
                if (!IsWait || _arguments == null) throw new InvalidOperationException("STEP_OBSERVATION_BINDING_MISSING");
                Observe(phase.RunId, phase.InstanceId); return;
            }
            var intent = JsonUtility.FromJson<FlowMutationPhaseIntent>(phase.PayloadJson);
            RequirePhase(phase, intent.restoring ? "capability.restore" : "capability.set");
            var record = JsonUtility.FromJson<FlowMutationRecord>(intent.recordJson);
            if (record == null || record.runId != phase.RunId || record.kind != Kind || record.binding == null
                || (!intent.restoring && record.ownerInstanceId != phase.InstanceId))
                throw FlowTargetService.Error("STEP_MUTATION_INTENT_INVALID", "The frozen mutation belongs to another action.");
            var shared = FlowStepJsonCodec.ParseObject(phase.ContextJson).Element("shared");
            var accepted = shared?.Element(intent.key);
            if (accepted == null || JsonUtility.ToJson(JsonUtility.FromJson<FlowMutationRecord>(FlowCapabilityJson.Json(accepted))) != JsonUtility.ToJson(record))
                throw FlowTargetService.Error("STEP_MUTATION_INTENT_INVALID", "The accepted shared baseline differs from the committed mutation.");
            UPilotEditorAutomationService.RequireMutationAllowed();
            var target = FlowTargetService.ResolveObject(record.selector, record.binding);
            var owner = ResolveMutationOwner(target, record); var actual = ReadMutation(owner, record.propertyPath);
            var expected = intent.restoring ? record.observed ?? record.requested : record.before;
            if (!FlowValueComparer.Matches(actual, expected))
                throw FlowTargetService.Error("STEP_MUTATION_BASELINE_CHANGED", "The exact target's frozen baseline changed before dispatch.");
            var desired = intent.restoring ? record.before : record.requested;
            bool changed = !FlowValueComparer.Matches(actual, desired);
            Action guard = () => { RequireOriginalNativeContinuation(phase, intent.serviceLifetime);
                if (FlowTargetService.ResolveObject(record.selector, record.binding) != target || ResolveMutationOwner(target, record) != owner)
                    throw FlowTargetService.Error("STEP_TARGET_STALE", "The original mutation owner was replaced."); };
            if (changed) WriteMutation(owner, record.propertyPath, desired, guard);
            var observed = ReadMutation(owner, record.propertyPath);
            if (intent.restoring) record.restored = FlowValueComparer.Matches(observed, desired);
            else { record.observed = observed; record.confirmed = FlowValueComparer.Matches(observed, desired); }
            SaveSharedValue(phase.RunId, phase.InstanceId, intent.key, JsonUtility.ToJson(record));
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(record));
            if (intent.restoring ? !record.restored : !record.confirmed)
                throw FlowTargetService.Error("STEP_MUTATION_UNVERIFIED", "The original effect returned without matching exact readback.");
            _binding = record.binding; PublishMutationResult(phase.RunId, phase.InstanceId, observed, changed, intent.restoring);
        }

        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsWait || !IsRunning) return;
            var previous = continuation.PreviousPhase;
            if (previous?.Operation != "capability.observe") throw new InvalidOperationException("FLOW_PHASE_PREDECESSOR_MISMATCH");
            ProposePhase(previous.RunId, previous.InstanceId, "observe" + continuation.ObservationRevision, "capability.observe", predecessorTicketId: previous.TicketId);
        }

        private Object ResolveMutationOwner(GameObject go, FlowMutationRecord record)
        {
            if (Kind == "object_set_active") return go;
            if (!ulong.TryParse(record.componentId, out var id)) throw new FormatException("Invalid component identity in restoration record.");
            var component = UPilotEntityIds.ObjectFromWireId(id) as Component;
            if (component == null || component.gameObject != go || component.GetType().FullName != record.componentType)
                throw FlowTargetService.Error("STEP_TARGET_STALE", "The original component no longer exists.");
            return component;
        }
        private FlowValue ReadMutation(Object owner, string path)
        {
            if (owner == null) throw FlowTargetService.Error("STEP_TARGET_STALE", "Mutation target was destroyed by its callback.");
            return Kind == "object_set_active" ? FlowValue.Boolean(((GameObject)owner).activeSelf) : FlowPropertyService.Read(owner, path);
        }
        private void WriteMutation(Object owner, string path, FlowValue value, Action guard = null)
        {
            if (Kind == "component_set") { FlowPropertyService.WriteCommitted(owner, path, value, guard); return; }
            var target = (GameObject)owner;
            if (!EditorApplication.isPlaying) { guard?.Invoke(); Undo.RecordObject(target, "UPilot Step Active State"); }
            guard?.Invoke(); target.SetActive(value.valueJson == "true");
            if (target != null && !EditorApplication.isPlaying)
            {
                guard?.Invoke(); EditorUtility.SetDirty(target); guard?.Invoke(); EditorSceneManager.MarkSceneDirty(target.scene);
                if (PrefabUtility.IsPartOfPrefabInstance(target)) { guard?.Invoke(); PrefabUtility.RecordPrefabInstancePropertyModifications(target); }
            }
        }
        private void PublishMutationResult(string runId, string instanceId, FlowValue actual, bool changed, bool restored)
        {
            if (actual != null)
            {
                PublishOutput(runId, instanceId, "value", actual.valueJson);
                PublishOutput(runId, instanceId, "valueJson", FlowValue.String(actual.valueJson).valueJson);
            }
            PublishOutput(runId, instanceId, "changed", changed ? "true" : "false");
            PublishOutput(runId, instanceId, "restored", restored ? "true" : "false");
            if (_binding != null) PublishOutput(runId, instanceId, "targetIdentity", JsonUtility.ToJson(_binding));
            Succeed();
        }

        private void ValidateRestorePlan(string instanceId, string contextJson, FlowCapabilityArguments arguments)
        {
            var root = FlowStepJsonCodec.ParseObject(contextJson);
            var steps = root.Element("plan")?.Element("steps");
            if (steps == null) return; // Standalone static argument inspection has no plan.
            var entries = steps.Elements().ToArray();
            int current = Array.FindIndex(entries, x => x.Element("instanceId")?.Value == instanceId);
            if (current < 0) throw new FormatException("The validating item is missing from its complete plan.");
            string id = entries[current].Element("stepId")?.Value;
            var producers = entries.Select((entry, index) => new { entry, index }).Where(p => p.entry.Element("stepId")?.Value == id
                    || p.entry.Element("stepId")?.Value == "upilot.object_set_active" || p.entry.Element("stepId")?.Value == "upilot.component_set")
                .Select(p => new { p.entry, p.index, args = FlowCapabilityArguments.Parse(p.entry.Element("arguments")?.Value ?? "",
                    p.entry.Element("stepId")?.Value == "upilot.component_set" ? "component_set"
                    : p.entry.Element("stepId")?.Value == "upilot.object_set_active" ? "object_set_active" : Kind) })
                .Where(p => !p.args.IsRestore && p.args.restoreKey == arguments.restoreKey).ToArray();
            if (producers.Length != 1) throw new FormatException("Each restoreKey requires exactly one setter in the complete plan.");
            if (arguments.IsRestore && producers[0].entry.Element("stepId")?.Value != id)
                throw new FormatException("Restoration must use the same Step type as the baseline owner.");
            if (arguments.IsRestore && (producers[0].index >= current || entries[current].Element("phase")?.Value != "Finally"))
                throw new FormatException("Restoration must be a Finally item following its setter.");
        }

        public FlowStepMetadata DescribeMetadata()
        {
            var properties = new XElement("properties", new XAttribute("type", "object"));
            foreach (string field in FlowCapabilityArguments.Fields(Kind))
            {
                string type = field == "target" ? "object" : field == "componentIndex" ? "integer" : field == "tolerance" ? "number"
                    : field == "expected" || field == "value" ? null : "string";
                var schema = new XElement(field, new XAttribute("type", "object"));
                if (type != null) schema.Add(new XElement("type", new XAttribute("type", "string"), type));
                if (field == "target")
                {
                    var targetFields = new XElement("properties", new XAttribute("type", "object"));
                    foreach (string name in new[] { "scenePath", "sceneGuid", "sceneHandle", "hierarchyPath", "globalObjectId", "instanceId" })
                        targetFields.Add(new XElement(name, new XAttribute("type", "object"), new XElement("type", new XAttribute("type", "string"), "string")));
                    targetFields.Add(new XElement("hierarchy", new XAttribute("type", "object"),
                        new XElement("type", new XAttribute("type", "string"), "array"),
                        new XElement("items", new XAttribute("type", "object"), new XElement("type", new XAttribute("type", "string"), "string"))));
                    schema.Add(targetFields, new XElement("additionalProperties", new XAttribute("type", "boolean"), "false"));
                }
                string[] choices = field == "action" ? new[] { "set", "restore" }
                    : field == "op" ? new[] { "eq", "contains", "gt", "gte", "lt", "lte", "approx" }
                    : field == "valueType" ? new[] { "boolean", "integer", "number", "string", "enum", "vector2", "vector3", "vector4", "color", "quaternion", "assetReference" }
                    : field == "condition" ? Kind == "scene_assert" ? new[] { "exists", "loaded", "active", "dirty", "rootCount" }
                    : ObservationKind == "asset_assert" ? new[] { "exists", "type", "guid", "property" }
                    : ObservationKind == "component_assert" ? new[] { "exists", "enabled", "property" }
                    : new[] { "exists", "activeSelf", "activeInHierarchy", "name", "tag", "layer" } : null;
                if (choices != null) schema.Add(new XElement("enum", new XAttribute("type", "array"),
                    choices.Select(choice => new XElement("item", new XAttribute("type", "string"), choice))));
                properties.Add(schema);
            }
            var argumentSchema = new XElement("root", new XAttribute("type", "object"),
                new XElement("type", new XAttribute("type", "string"), "object"), properties,
                new XElement("additionalProperties", new XAttribute("type", "boolean"), "false"));
            string[] required = Setter ? new[] { "restoreKey" } : ObservationKind == "component_assert" || Kind == "object_assert" ? Array.Empty<string>()
                : Kind.StartsWith("object_", StringComparison.Ordinal) ? new[] { "target" } : Array.Empty<string>();
            argumentSchema.Add(new XElement("required", new XAttribute("type", "array"), required.Select(name => new XElement("item", new XAttribute("type", "string"), name))));
            return new FlowStepMetadata { argumentSchema = FlowStepJsonCodec.WriteJson(argumentSchema),
                allowedModes = new[] { "edit", "play", "pause" }, requirements = Setter ? new[] { "authoritativeEditor", "writeAccess" } : new[] { "authoritativeEditor" },
                resourceClaims = Setter ? new[] { "targetMutation" } : Array.Empty<string>(), completionKind = "observedResult",
                recoverySupport = "unsupported", supportsBoundInputs = true,
                inputSchema = "{\"type\":\"object\",\"properties\":{\"" + (Setter ? "value" : "expected") + "\":{},\""
                    + (Setter ? "valueJson" : "expectedJson") + "\":{\"type\":\"string\"}},\"additionalProperties\":false}",
                outputSchema = "{\"type\":\"object\",\"properties\":{\"value\":{},\"valueJson\":{\"type\":\"string\"},\"matched\":{\"type\":\"boolean\"},\"changed\":{\"type\":\"boolean\"},\"restored\":{\"type\":\"boolean\"},\"targetIdentity\":{\"type\":\"object\"}},\"additionalProperties\":false}" };
        }
    }
}
