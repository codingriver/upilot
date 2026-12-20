using CodingRiver.UPilot.Flow;
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed class SelectionStepArguments
    {
        internal SelectionSetPayload selection = new SelectionSetPayload();
        internal bool hasGameObjects, hasAssets, hasCount;
        internal int count;

        internal static SelectionStepArguments Parse(string json, bool assertion)
        {
            var root = assertion
                ? FlowCapabilityJson.Object(json, "gameObjectIds", "assetPaths", "selectionCount")
                : FlowCapabilityJson.Object(json, "gameObjectIds", "assetPaths");
            var result = new SelectionStepArguments();
            var ids = root.Element("gameObjectIds");
            result.hasGameObjects = ids != null;
            if (ids != null)
            {
                FlowStepJsonCodec.RequireType(ids, "array");
                foreach (var item in ids.Elements())
                {
                    FlowStepJsonCodec.RequireType(item, "number");
                    if (!ulong.TryParse(item.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id == 0)
                        throw new FormatException("gameObjectIds must contain positive UInt64 integers.");
                    result.selection.gameObjectIds.Add(id);
                }
            }
            var paths = root.Element("assetPaths");
            result.hasAssets = paths != null;
            if (paths != null)
            {
                FlowStepJsonCodec.RequireType(paths, "array");
                foreach (var item in paths.Elements())
                {
                    FlowStepJsonCodec.RequireType(item, "string");
                    if (string.IsNullOrWhiteSpace(item.Value)) throw new FormatException("assetPaths must contain nonempty strings.");
                    result.selection.assetPaths.Add(item.Value);
                }
            }
            result.hasCount = root.Element("selectionCount") != null;
            if (result.hasCount)
            {
                result.count = FlowCapabilityJson.Integer(root, "selectionCount");
                if (result.count < 0) throw new FormatException("selectionCount must be nonnegative.");
            }
            if (assertion ? !result.hasGameObjects && !result.hasAssets && !result.hasCount
                : result.selection.gameObjectIds.Count == 0 && result.selection.assetPaths.Count == 0)
                throw new FormatException(assertion ? "At least one selection expectation is required."
                    : "At least one selection target is required; use selection_clear to clear selection.");
            return result;
        }

        internal bool Matches(SelectionResultPayload actual) =>
            (!hasCount || actual.selectionCount == count)
            && (!hasGameObjects || new HashSet<ulong>(selection.gameObjectIds).SetEquals(actual.selectedGameObjectIds))
            && (!hasAssets || new HashSet<string>(selection.assetPaths, StringComparer.Ordinal).SetEquals(actual.selectedAssetPaths));

        internal static FlowStepMetadata Metadata(string kind)
        {
            string properties = kind == "clear" ? "" : "\"gameObjectIds\":{\"type\":\"array\",\"items\":{\"type\":\"integer\"}},"
                + "\"assetPaths\":{\"type\":\"array\",\"items\":{\"type\":\"string\"}}"
                + (kind == "assert" ? ",\"selectionCount\":{\"type\":\"integer\"}" : "");
            return new FlowStepMetadata
            {
                argumentSchema = "{\"type\":\"object\",\"properties\":{" + properties + "},\"additionalProperties\":false}",
                allowedModes = new[] { "edit", "play", "pause" },
                requirements = kind == "assert" ? new[] { "authoritativeEditor" } : new[] { "authoritativeEditor", "writeAccess" },
                resourceClaims = kind == "assert" ? Array.Empty<string>() : new[] { "editorSelection" },
                completionKind = "observedResult", recoverySupport = "unsupported",
                inputSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
                outputSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            };
        }
    }

    [Serializable]
    internal sealed class SelectionStepCheckpoint
    {
        public bool intent, confirmed;
        public string arguments;
        public SelectionResultPayload before, observed;
        public SelectionClearResultPayload clearReceipt;
    }

    [Serializable] internal sealed class SelectionPhaseIntent
    {
        public string evidenceJson;
        public UPilotSelectionService.PreparedStepSelection prepared;
    }

    [FlowStep("upilot.selection_set", Subtitle = "设置编辑器选择对象", Description = "一次性选择所有指定的 GameObject 或资源，并验证完整选择集合。")]
    public sealed class SelectionSetStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { SelectionStepArguments.Parse(arguments, false); return ValidationOk(); }
            catch (FormatException ex) { return ValidationError("STEP_SELECTION_ARGUMENT_INVALID", ex.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            var input = SelectionStepArguments.Parse(arguments, false);
            UPilotEditorAutomationService.RequireMutationAllowed();
            var evidence = new SelectionStepCheckpoint { arguments = arguments, intent = true, before = UPilotSelectionService.GetSelection() };
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (AcceptedExecution)
            {
                ProposePhase(runId, instanceId, "selection", "editor.selection.set", JsonUtility.ToJson(new SelectionPhaseIntent {
                    evidenceJson = JsonUtility.ToJson(evidence), prepared = UPilotSelectionService.PrepareStepSelection(input.selection) })); return;
            }
            try { evidence.observed = UPilotSelectionService.SetSelection(input.selection, requireAll: true); }
            catch (Exception ex)
            {
                throw new FlowStepException("STEP_SELECTION_SET_FAILED", "Selection could not be confirmed; no action will be replayed.", ex);
            }
            evidence.confirmed = true;
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            Succeed();
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "editor.selection.set"); UPilotEditorAutomationService.RequireMutationAllowed();
            var intent = JsonUtility.FromJson<SelectionPhaseIntent>(phase.PayloadJson);
            var evidence = JsonUtility.FromJson<SelectionStepCheckpoint>(intent.evidenceJson);
            evidence.observed = UPilotSelectionService.SetPreparedStepSelection(intent.prepared); evidence.confirmed = true;
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(evidence)); Succeed();
        }
        public FlowStepMetadata DescribeMetadata() => SelectionStepArguments.Metadata("set");
    }

    [FlowStep("upilot.selection_clear", Subtitle = "清空编辑器选择对象", Description = "清空一次编辑器选择，并验证选择集合与活动对象均为空。")]
    public sealed class SelectionClearStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { FlowCapabilityJson.Object(arguments); return ValidationOk(); }
            catch (FormatException ex) { return ValidationError("STEP_SELECTION_ARGUMENT_INVALID", ex.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            FlowCapabilityJson.Object(arguments);
            UPilotEditorAutomationService.RequireMutationAllowed();
            var evidence = new SelectionStepCheckpoint { arguments = arguments, intent = true, before = UPilotSelectionService.GetSelection() };
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (AcceptedExecution)
            {
                ProposePhase(runId, instanceId, "selection", "editor.selection.clear", JsonUtility.ToJson(new SelectionPhaseIntent {
                    evidenceJson = JsonUtility.ToJson(evidence), prepared = UPilotSelectionService.PrepareStepSelection(null, true) })); return;
            }
            try { evidence.clearReceipt = UPilotSelectionService.ClearSelection(); }
            catch (Exception ex) { throw new FlowStepException("STEP_SELECTION_CLEAR_FAILED", "Clearing selection failed.", ex); }
            evidence.confirmed = evidence.clearReceipt.ok && evidence.clearReceipt.businessEffectVerified;
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
            if (!evidence.confirmed)
                throw new FlowStepException("STEP_SELECTION_CLEAR_FAILED", "Selection clear readback was not verified.");
            Succeed();
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "editor.selection.clear"); UPilotEditorAutomationService.RequireMutationAllowed();
            var intent = JsonUtility.FromJson<SelectionPhaseIntent>(phase.PayloadJson);
            var evidence = JsonUtility.FromJson<SelectionStepCheckpoint>(intent.evidenceJson);
            evidence.clearReceipt = UPilotSelectionService.ClearPreparedStepSelection(intent.prepared);
            evidence.observed = UPilotSelectionService.GetSelection(); evidence.confirmed = evidence.clearReceipt.ok && evidence.clearReceipt.businessEffectVerified;
            SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(evidence));
            if (!evidence.confirmed) throw new FlowStepException("STEP_SELECTION_CLEAR_FAILED", "Exact selection clear readback failed.");
            Succeed();
        }
        public FlowStepMetadata DescribeMetadata() => SelectionStepArguments.Metadata("clear");
    }

    [FlowStep("upilot.selection_assert", Subtitle = "验证编辑器选择对象", Description = "验证选择数量或精确的 GameObject／资源集合，不改变选择状态。")]
    public sealed class SelectionAssertStep : FlowReadOnlyStepBase, IFlowStepMetadataProvider
    {
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { SelectionStepArguments.Parse(arguments, true); return ValidationOk(); }
            catch (FormatException ex) { return ValidationError("STEP_SELECTION_ARGUMENT_INVALID", ex.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            var input = SelectionStepArguments.Parse(arguments, true);
            var evidence = new SelectionStepCheckpoint { arguments = arguments, observed = UPilotSelectionService.GetSelection() };
            evidence.confirmed = input.Matches(evidence.observed);
            string checkpoint = JsonUtility.ToJson(evidence);
            SaveCheckpoint(runId, instanceId, checkpoint);
            if (!evidence.confirmed) Fail("STEP_SELECTION_ASSERT_FAILED", "Selection did not match the requested count/sets.", checkpoint);
            else Succeed();
        }
        public FlowStepMetadata DescribeMetadata() => SelectionStepArguments.Metadata("assert");
    }
}
