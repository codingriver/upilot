using System;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    internal sealed class FlowCreatedTargetRecord
    {
        public string runId, sourceInstanceId, sourceStepId, arguments;
        public string instanceId, componentId, componentType, assetPath, assetGuid, receiptJson;
        public bool intent, identityRecorded, confirmed, created;
        public FlowObjectSelector selector;
        public FlowObjectBinding binding;
    }

    /// <summary>Case-local creation receipts in the existing shared checkpoint; never a resource manager.</summary>
    internal static class FlowCreatedTargets
    {
        internal static string Key(string sourceInstanceId) => "upilot.created." + sourceInstanceId;
        internal static readonly string[] ObjectCreators = { "upilot.object_create", "upilot.prefab_instantiate", "upilot.object_duplicate" };
        internal static readonly string[] ComponentCreators = { "upilot.component_add" };
        private static readonly string[] AssetCreators = { "upilot.asset_copy", "upilot.asset_create_folder", "upilot.prefab_create", "upilot.material_create" };

        internal static void ValidateSource(string sourceInstanceId, string instanceId, string contextJson, bool component) =>
            ValidateSource(sourceInstanceId, instanceId, contextJson, component ? ComponentCreators : ObjectCreators);

        internal static void ValidateAssetSource(string sourceInstanceId, string instanceId, string contextJson) =>
            ValidateSource(sourceInstanceId, instanceId, contextJson, AssetCreators);

        private static void ValidateSource(string sourceInstanceId, string instanceId, string contextJson, string[] kinds)
        {
            if (string.IsNullOrWhiteSpace(sourceInstanceId) || sourceInstanceId != sourceInstanceId.Trim())
                throw new FormatException("sourceInstanceId must be a nonempty exact Step instance ID.");
            var plan = FlowStepJsonCodec.ParseObject(contextJson).Element("plan");
            var entries = plan?.Element("steps")?.Elements().ToArray();
            if (entries == null) return; // Standalone syntax inspection has no complete plan.
            int current = Array.FindIndex(entries, item => item.Element("instanceId")?.Value == instanceId);
            int source = Array.FindIndex(entries, item => item.Element("instanceId")?.Value == sourceInstanceId);
            if (current < 0 || source < 0 || source >= current
                || !kinds.Contains(entries[source].Element("stepId")?.Value, StringComparer.Ordinal))
                throw new FormatException("sourceInstanceId must name a preceding compatible creation Step in this Case.");
        }

        internal static FlowCreatedTargetRecord Read(string contextJson, string runId, string sourceInstanceId,
            bool component, bool allowUndispatched = false, bool requireConfirmed = true)
        {
            sourceInstanceId = ResolveSourceInstance(contextJson, runId, sourceInstanceId);
            var shared = FlowStepJsonCodec.ParseObject(contextJson).Element("shared");
            if (shared == null) throw new FormatException("Missing shared checkpoint context.");
            var value = FlowSchemaApi.Property(shared, Key(sourceInstanceId));
            if (value == null)
            {
                if (allowUndispatched) return null;
                throw Error("STEP_CREATED_SOURCE_MISSING", "The source Step has no creation receipt.");
            }
            var record = JsonUtility.FromJson<FlowCreatedTargetRecord>(FlowCapabilityJson.Json(value));
            if (record == null || record.runId != runId || record.sourceInstanceId != sourceInstanceId
                || !(component ? ComponentCreators : ObjectCreators).Contains(record.sourceStepId, StringComparer.Ordinal))
                throw Error("STEP_CREATED_RECORD_INVALID", "The creation receipt belongs to a different source or Run.");
            if (!record.intent)
            {
                if (allowUndispatched) return null;
                throw Error("STEP_CREATED_SOURCE_MISSING", "The source Step did not dispatch creation.");
            }
            if (!record.identityRecorded || record.selector == null || record.binding == null
                || !ulong.TryParse(record.instanceId, NumberStyles.None, CultureInfo.InvariantCulture, out var objectId) || objectId == 0
                || record.selector.instanceId != record.instanceId || record.binding.instanceId != record.instanceId
                || string.IsNullOrEmpty(record.binding.domain) || string.IsNullOrEmpty(record.binding.sceneHandle)
                || component && (!ulong.TryParse(record.componentId, NumberStyles.None, CultureInfo.InvariantCulture, out var componentId)
                    || componentId == 0 || string.IsNullOrEmpty(record.componentType) || !record.componentType.Contains(".")))
                throw Error("STEP_CREATED_OUTCOME_UNKNOWN", "Creation was dispatched but its exact identity was not recorded; no replacement will be selected.");
            if (!record.created || requireConfirmed && !record.confirmed)
                throw Error("STEP_CREATED_SOURCE_UNCONFIRMED", "The source Step's owned creation was not confirmed.");
            // JsonUtility materializes a serialized null hierarchy array as an empty array.
            // The receipt is identity-only; reconstruct that selector after validating the
            // persisted IDs, while retaining the original domain and scene binding.
            record.selector = new FlowObjectSelector { instanceId = record.instanceId };
            return record;
        }

        internal static string ResolveSourceInstance(string contextJson, string runId, string source)
        {
            var mapping = FlowStepJsonCodec.ParseObject(contextJson).Element("sourceOccurrences");
            if (mapping == null) throw Error("FLOW_CREATED_SOURCE_CONTEXT_REQUIRED", "The original Case occurrence mapping is required.");
            if (mapping.Element("contract")?.Value != "upilot.flow.source-occurrences/1"
                || mapping.Element("runId")?.Value != runId || mapping.Element("entries") == null)
                throw Error("FLOW_CREATED_SOURCE_CONTEXT_INVALID", "The original Case occurrence mapping is unverified.");
            var entries = mapping.Element("entries").Elements().ToArray();
            var exact = entries.Where(x => x.Element("instanceId")?.Value == source).ToArray();
            if (exact.Length == 1) return source;
            var aliases = entries.Where(x => x.Element("nodeId")?.Value == source).ToArray();
            if (exact.Length != 0 || aliases.Length != 1 || string.IsNullOrWhiteSpace(aliases[0].Element("instanceId")?.Value))
                throw Error("FLOW_CREATED_SOURCE_AMBIGUOUS", "sourceInstanceId must identify one preceding occurrence in this exact Case; repeated node aliases are not inferred.");
            return aliases[0].Element("instanceId").Value;
        }

        internal static GameObject ResolveObject(FlowCreatedTargetRecord record, bool allowMissing = false) =>
            FlowTargetService.ResolveObject(record.selector, record.binding, allowMissing);

        internal static FlowCreatedTargetRecord ReadAsset(string contextJson, string runId, string sourceInstanceId)
        {
            sourceInstanceId = ResolveSourceInstance(contextJson, runId, sourceInstanceId);
            var shared = FlowStepJsonCodec.ParseObject(contextJson).Element("shared");
            if (shared == null) throw new FormatException("Missing shared checkpoint context.");
            var value = FlowSchemaApi.Property(shared, Key(sourceInstanceId));
            if (value == null) return null;
            var record = JsonUtility.FromJson<FlowCreatedTargetRecord>(FlowCapabilityJson.Json(value));
            if (record == null || record.runId != runId || record.sourceInstanceId != sourceInstanceId
                || !AssetCreators.Contains(record.sourceStepId, StringComparer.Ordinal))
                throw Error("STEP_CREATED_RECORD_INVALID", "The asset creation receipt belongs to a different source or Run.");
            if (!record.intent) return null;
            if (!record.identityRecorded || !record.confirmed || string.IsNullOrEmpty(record.assetPath)
                || string.IsNullOrEmpty(record.assetGuid) || record.assetGuid.Length != 32 || !record.assetGuid.All(Uri.IsHexDigit)
                || record.sourceStepId != "upilot.asset_create_folder" && !record.created)
                throw Error("STEP_CREATED_OUTCOME_UNKNOWN", "Asset creation was dispatched without a confirmed identity; no path will be guessed for cleanup.");
            UPilotAssetService.ValidateStepAssetPath(record.assetPath);
            return record;
        }

        internal static Component ResolveComponent(FlowCreatedTargetRecord record, bool allowMissing = false)
        {
            var owner = ResolveObject(record, allowMissing);
            if (owner == null) return null;
            if (!ulong.TryParse(record.componentId, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
                throw Error("STEP_CREATED_RECORD_INVALID", "The recorded component identity is invalid.");
            var component = UPilotEntityIds.ObjectFromWireId(id) as Component;
            if (component == null)
            {
                if (allowMissing) return null;
                throw Error("STEP_COMPONENT_NOT_FOUND", "The created component no longer exists.");
            }
            if (component.gameObject != owner || component.GetType().FullName != record.componentType)
                throw Error("STEP_TARGET_STALE", "The recorded component no longer matches its original owner and type.");
            return component;
        }

        internal static FlowStepException Error(string code, string message) => new(code, message);
    }
}
