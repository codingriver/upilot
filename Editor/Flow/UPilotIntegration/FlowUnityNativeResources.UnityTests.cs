using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed partial class FlowUnityNativeResources
    {
        // Preparation is a frozen request and exact owner identity only. No TestRunnerApi,
        // callbacks, discovery, store writes, mode changes or native admission occur here.
        internal static TestRunPayload ParseUnityTestRequest(string json)
        {
            var root = FlowCapabilityJson.Object(json, "testMode", "testNames", "fixtures", "assemblies", "categories",
                "matchMode", "requireAllSelectorsMatch", "expectedSelectionDomain", "expectedSelectionSnapshotId", "dirtyScenePolicy");
            var result = new TestRunPayload {
                testMode = FlowCapabilityJson.String(root, "testMode", "EditMode"),
                matchMode = FlowCapabilityJson.String(root, "matchMode", "union"),
                requireAllSelectorsMatch = FlowCapabilityJson.Boolean(root, "requireAllSelectorsMatch", true),
                expectedSelectionDomain = FlowCapabilityJson.String(root, "expectedSelectionDomain"),
                expectedSelectionSnapshotId = FlowCapabilityJson.String(root, "expectedSelectionSnapshotId"),
                dirtyScenePolicy = FlowCapabilityJson.String(root, "dirtyScenePolicy", "block"),
            };
            if (result.testMode != "EditMode" && result.testMode != "PlayMode") throw new FormatException("FLOW_UTF_TEST_MODE_INVALID");
            if (result.testMode == "PlayMode") throw new NotSupportedException("Flow native PlayMode execution awaits verified original-GUID Domain Reload observation; Execute cannot be replayed.");
            if (result.matchMode != "union" && result.matchMode != "intersection") throw new FormatException("FLOW_UTF_MATCH_MODE_INVALID");
            // A Flow test Step cannot implicitly save or discard user scenes.
            if (result.dirtyScenePolicy != "block") throw new FormatException("FLOW_UTF_EXPLICIT_SCENE_PREPARATION_REQUIRED");
            string[] Strings(string key)
            {
                var field = root.Element(key); if (field == null) return null;
                FlowStepJsonCodec.RequireType(field, "array");
                return field.Elements().Select(item => {
                    FlowStepJsonCodec.RequireType(item, "string");
                    if (string.IsNullOrWhiteSpace(item.Value)) throw new FormatException("FLOW_UTF_SELECTOR_EMPTY");
                    return item.Value;
                }).ToArray();
            }
            result.testNames = Strings("testNames"); result.fixtures = Strings("fixtures");
            result.assemblies = Strings("assemblies"); result.categories = Strings("categories");
            UPilotTestService.ValidateSelectors(result.testNames, result.fixtures,
                result.assemblies, result.categories, result.matchMode);
            UPilotTestService.ValidateExpectedSelectionIdentity(result.expectedSelectionDomain, result.expectedSelectionSnapshotId);
            return result;
        }
        private FlowNativeResourceObservation PrepareUnityTest(FlowNativeResourceRequest request)
        {
            ParseUnityTestRequest(request.PayloadJson);
            var owner = new FlowTestRunOwner { runId = request.RunId, operationId = request.OperationId, instanceId = request.InstanceId,
                resourceId = request.ResourceId, executeTicketId = "", deadlineUtcMs = request.DeadlineUtcMs,
                serviceLifecycleId = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime };
            var facts = new Facts { runId = request.RunId, instanceId = request.InstanceId, resourceId = request.ResourceId,
                editorIdentity = _editorIdentity, testOwnerJson = JsonUtility.ToJson(owner), testRequestJson = request.PayloadJson };
            return Result(facts);
        }
        private static FlowTestRunOwner UnityTestOwner(FlowNativeResourceRequest request, Facts facts)
        {
            Identity(request, facts);
            var owner = JsonUtility.FromJson<FlowTestRunOwner>(facts.testOwnerJson);
            if (owner == null || owner.runId != request.RunId || owner.operationId != request.OperationId
                || owner.instanceId != request.InstanceId || owner.resourceId != request.ResourceId)
                throw new InvalidDataException("FLOW_UTF_ORIGINAL_OWNER_MISMATCH");
            return owner;
        }
        private static UPilotTestService OriginalTestService() => UPilotTestService.Instance
            ?? throw new InvalidOperationException("FLOW_UTF_EXISTING_TEST_SERVICE_UNAVAILABLE");
        private static FlowNativeResourceObservation ApplyUnityTest(Facts facts, UPilotTestService.FlowNativeRunObservation observed)
        {
            if (observed == null) throw new InvalidDataException("FLOW_UTF_NATIVE_OBSERVATION_REQUIRED");
            facts.testOfficialGuid = observed.OfficialGuid; facts.testAdmissionId = observed.AdmissionId;
            facts.testSourceJson = observed.SourceJson; facts.testRunnerState = observed.RunnerState;
            facts.testOutcome = observed.Outcome; facts.testDiagnostic = observed.Diagnostic;
            facts.testEditorCleanupReady = observed.EditorCleanupReady;
            facts.testEvidencePending = observed.EvidencePending; facts.testOwnershipUnknown = observed.OwnershipUnknown;
            facts.testResultAuthoritative = observed.ResultAuthoritative; facts.testCancelRequested = observed.CancelRequested;
            facts.testCancelAccepted = observed.CancelAccepted; facts.testNoTests = observed.NoTests;
            facts.testOwnedDiscovery = observed.OwnedDiscovery; facts.testOwnedApi = observed.OwnedApi; facts.testOwnedCallback = observed.OwnedCallback;
            facts.acquired = !string.IsNullOrEmpty(observed.AdmissionId);
            facts.released = observed.ResourcesReleased && !observed.OwnedDiscovery && !observed.OwnedApi && !observed.OwnedCallback;
            facts.terminal = observed.Terminal && facts.released && observed.RunnerState == "inactive";
            facts.verified = facts.terminal && observed.ResultAuthoritative && !observed.EvidencePending && !observed.OwnershipUnknown;
            return Result(facts, observed.OwnershipUnknown ? "FLOW_UTF_NATIVE_OWNERSHIP_UNKNOWN" : "");
        }
        private FlowNativeResourceObservation ObserveUnityTest(FlowNativeResourceRequest request, string ownedFactsJson)
        {
            FlowExecutionService.RequireMainThread();
            var facts = Decode<Facts>(ownedFactsJson); var owner = UnityTestOwner(request, facts); owner.Validate();
            // This calls only the existing service's pure observation path. It cannot flush
            // pending evidence, reattach callbacks, cancel or release an API.
            return ApplyUnityTest(facts, OriginalTestService().ObserveFlowNativeRun(owner, facts.testOfficialGuid));
        }
        private async Task<FlowNativeResourceObservation> ExecuteUnityTestAsync(FlowCommittedResourcePhase phase,
            Action mainGuard, Action workerGuard, Action actionGuard)
        {
            if (mainGuard == null || workerGuard == null || actionGuard == null) throw new ArgumentNullException("Original Flow owner guards are required.");
            mainGuard(); FlowExecutionService.RequireMainThread();
            var facts = Decode<Facts>(phase.OwnedFactsJson); var owner = UnityTestOwner(phase.Resource, facts);
            var diagnostics = FlowStepDiagnostics.Capture(phase.Resource.InstanceId, phase.Resource.OperationId);
            if (string.IsNullOrWhiteSpace(phase.TicketId)) throw new InvalidDataException("FLOW_UTF_COMMITTED_TICKET_REQUIRED");
            var service = OriginalTestService();
            try
            {
                UPilotTestService.FlowNativeRunObservation observed;
                if (phase.Operation == FlowNativeResourceOperation.TestExecute)
                {
                    if (!string.IsNullOrEmpty(owner.executeTicketId) || facts.acquireDispatched)
                        throw new InvalidOperationException("FLOW_UTF_EXECUTE_NOT_REPLAYABLE");
                    owner.executeTicketId = phase.TicketId; owner.Validate();
                    facts.testOwnerJson = JsonUtility.ToJson(owner); facts.acquireDispatched = true;
                    var payload = ParseUnityTestRequest(facts.testRequestJson);
                    payload.requestId = owner.runId; payload.operationId = owner.operationId;
                    observed = await service.StartFlowNativeRunAsync(owner, payload, mainGuard, workerGuard, actionGuard);
                }
                else
                {
                    owner.Validate();
                    if (phase.Operation == FlowNativeResourceOperation.Observe)
                    {
                        await service.FlushFlowNativeEvidenceAsync(owner, mainGuard, workerGuard, phase.Resource.DeadlineUtcMs);
                        observed = service.ObserveFlowNativeRun(owner, facts.testOfficialGuid);
                    }
                    else if (phase.Operation == FlowNativeResourceOperation.TestCancel)
                        observed = await service.CancelFlowNativeRunAsync(owner, facts.testOfficialGuid, phase.TicketId,
                            mainGuard, workerGuard, phase.Resource.DeadlineUtcMs, actionGuard);
                    else if (phase.Operation == FlowNativeResourceOperation.Release)
                        observed = await service.ReleaseFlowNativeRunAsync(owner, facts.testOfficialGuid, phase.TicketId,
                            mainGuard, workerGuard, phase.Resource.DeadlineUtcMs, actionGuard);
                    else throw new InvalidDataException("FLOW_UTF_OPERATION_UNSUPPORTED");
                }
                mainGuard(); return ApplyUnityTest(facts, observed);
            }
            catch (Exception error)
            {
                // Preserve partial physical effects/GUID/owner history without new cleanup,
                // replay, callback registration or a replacement parent/native writer.
                try { ApplyUnityTest(facts, service.ObserveFlowNativeRun(owner, facts.testOfficialGuid)); }
                catch (Exception observationError)
                {
                    diagnostics.Exception(observationError, "Flow UTF partial observation failed for " + facts.resourceId);
                    facts.testOwnershipUnknown = true;
                }
                facts.terminal = facts.verified = false;
                return Result(facts, "FLOW_UTF_NATIVE_UNVERIFIED", error);
            }
        }
    }
}
