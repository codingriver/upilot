using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        [Serializable] private sealed class FlowMessage { public FlowRequest payload; }
        [Serializable] private sealed class FlowRequest
        {
            public string planJson, operationId, runId, expectedPlanHash, hashFormat, initialCommandId, initialControl, flowGeneration;
            internal bool omitJUnit;
        }

        // Capability of this exact compiled plan; static preview never grants execution permission.
        internal static string FlowExecutionRejection(FlowPlan plan)
        {
            if (plan == null) return "FLOW_ACCEPTED_PLAN_REQUIRED";
            string fixtures = FlowServiceBinding.RequireService<IFlowFixtureCapabilityServices>().CheckRuntimeSupport(plan);
            if (!string.IsNullOrEmpty(fixtures)) return fixtures;
            return plan.Cases.SelectMany(item => FlowExecutionNodes(item.Normal).Concat(FlowExecutionNodes(item.Finally)))
                .OfType<FlowAction>().Any(action => action.PhaseProtocolVersion != 1)
                ? "FLOW_V2_PHASE_PROTOCOL_REQUIRED" : "";
        }
        private static IEnumerable<FlowNode> FlowExecutionNodes(FlowNode node)
        {
            if (node == null) yield break;
            yield return node;
            IEnumerable<FlowNode> children = node is FlowSequence sequence ? sequence.Children
                : node is FlowIf branch ? new[] { branch.Then, branch.Else }
                : node is FlowBoundedLoop loop ? new[] { loop.Probe, loop.Body } : Array.Empty<FlowNode>();
            foreach (var child in children)
                foreach (var descendant in FlowExecutionNodes(child)) yield return descendant;
        }
        private static AdmissionResult AdmitFlowPlan(FlowRequest request, out FlowPlan plan)
        {
            RequireMainThread();
            var validation = ValidateFlowPlan(request.planJson, Registry.CoreRegistry, out plan);
            if (!string.IsNullOrEmpty(request.operationId)) JournalValidation(request.operationId, validation, plan);
            if (!validation.ok) return new AdmissionResult { ok = false, code = "FLOW_PLAN_INVALID", message = JsonUtility.ToJson(validation) };
            string rejection = validation.executionRejectionCode;
            if (string.IsNullOrEmpty(rejection) && (string.IsNullOrEmpty(request.expectedPlanHash) || string.IsNullOrEmpty(request.hashFormat)))
                rejection = "FLOW_EXPECTED_PLAN_HASH_REQUIRED";
            if (string.IsNullOrEmpty(rejection) && (request.hashFormat != plan.HashFormat || request.expectedPlanHash != plan.PlanHash))
                rejection = "FLOW_PLAN_HASH_MISMATCH";
            if (string.IsNullOrEmpty(rejection)) rejection = FlowServiceBinding.RequireService<IFlowYamlAggregatePlanImportService>().CheckStartConfiguration(plan);
            if (string.IsNullOrEmpty(rejection) && !(s_executor?.CoreExecutor is IFlowV2Executor)) rejection = "FLOW_EXECUTOR_UNAVAILABLE";
            // The public boundary must reject occupation; Core independently rechecks fresh facts and registrations.
            if (string.IsNullOrEmpty(rejection)) rejection = FlowServiceBinding.RequireService<IFlowFixtureInvocationServices>().CheckStartInvocation(plan);
            if (string.IsNullOrEmpty(rejection))
            {
                var admission = s_executor.CheckAcceptedPlanAdmission(plan);
                if (!admission.ok) return admission;
            }
            if (string.IsNullOrEmpty(rejection) && s_executor.CoreExecutor is IFlowHandoffDiagnostics inspector)
            {
                var handoff = inspector.GetHandoffDiagnostic();
                if (handoff?.blocksSuccessor == true)
                    return HandoffRejection(handoff);
            }
            return new AdmissionResult { ok = string.IsNullOrEmpty(rejection), code = rejection ?? "", message = rejection ?? "",
                responsibility = (s_executor?.CoreExecutor as IFlowResponsibilityDiagnostics)?.GetResponsibilitySnapshot() };
        }
        private static AdmissionResult HandoffRejection(FlowHandoffDiagnostic diagnostic) => new() {
            ok = false, code = diagnostic.code, message = diagnostic.detail, handoff = diagnostic.DetachedCopy(),
            responsibility = (s_executor?.CoreExecutor as IFlowResponsibilityDiagnostics)?.GetResponsibilitySnapshot()
        };
        private static string StartFlowJson(FlowRequest request)
        {
            FlowJournal.Record(request.operationId, "start.requested", "请求启动，重新检查参数、计划身份和当前准入");
            try
            {
                string result = StartFlowJsonCore(request);
                FlowJournal.Record(request.operationId, "start.response", result,
                    FlowSchemaApi.Property(FlowStepJsonCodec.ParseObject(result), "started")?.Value == "false" ? "ERROR" : "INFO");
                return result;
            }
            catch (Exception error) { FlowJournal.Record(request.operationId, "start.error", error.ToString(), "EXCEPTION"); throw; }
        }
        private static string StartFlowJsonCore(FlowRequest request)
        {
            if (request.flowGeneration != CurrentResetGeneration)
                return JsonUtility.ToJson(new StateResult { ok = false, started = false, terminal = true,
                    operationId = request.operationId, code = "FLOW_HARD_RESET", error = "FLOW_HARD_RESET", status = "Aborted" });
            var admission = AdmitFlowPlan(request, out var plan);
            if (!admission.ok) return JsonUtility.ToJson(RejectedStart(admission, request.operationId));
            FlowJournal.Plan(request.operationId, plan);
            FlowJournal.Record(request.operationId, "admission.passed", "启动检查通过；后续观察原接纳回执");
            if (string.IsNullOrWhiteSpace(request.operationId))
                return JsonUtility.ToJson(RejectedStart(new AdmissionResult { ok = false, code = "FLOW_OPERATION_ID_REQUIRED" }, request.operationId));
            try
            {
                var artifact = new FlowAcceptedPlanCheckpoint {
                    canonicalJson = plan.CanonicalJson, hashFormat = plan.HashFormat, sha256 = plan.PlanHash,
                    sourceJson = plan.SourceJson, sourceMapJson = plan.SourceMapJson, omitJUnitForAdmission = request.omitJUnit };
                FlowStartReceipt receipt;
                if (string.IsNullOrEmpty(request.initialControl))
                    receipt = ((IFlowV2Executor)s_executor.CoreExecutor).StartAccepted(artifact, request.operationId);
                else
                {
                    if (!Enum.TryParse(request.initialControl, false, out FlowControlCommandKind control)
                        || !Enum.IsDefined(typeof(FlowControlCommandKind), control)) throw new ArgumentException("FLOW_V2_CONTROL_INVALID");
                    if (!(s_executor.CoreExecutor is IFlowInitialControlExecutor controlled)) throw new InvalidOperationException("FLOW_V2_CONTROL_UNSUPPORTED");
                    receipt = controlled.StartAccepted(artifact, request.operationId, request.initialCommandId, control);
                }
                return JsonUtility.ToJson(ReadPublicSuite(receipt.SuiteRunId, receipt.OperationId));
            }
            catch (FlowHandoffRejectedException error)
            {
                return JsonUtility.ToJson(RejectedStart(HandoffRejection(error.Diagnostic), request.operationId, error));
            }
            catch (InvalidOperationException error) when (IsAdmissionRejectionCode(error.Message)
                || error.Message == "FLOW_V2_IMPLEMENTATION_CHANGED" || error.Message == "FLOW_V2_METADATA_CHANGED"
                || error.Message == "FLOW_V2_PHASE_PROTOCOL_REQUIRED" || FlowServiceBinding.RequireService<IFlowFixtureCapabilityServices>().IsRuntimeRejectionCode(error.Message))
            {
                Logger.ReportFailure("FLOW", "Runtime admission rejected: " + error.Message, error, terminal: true);
                return JsonUtility.ToJson(RejectedStart(new AdmissionResult { ok = false, code = error.Message, message = error.Message }, request.operationId));
            }
            finally { RefreshUpdateSubscription(); }
        }
        internal static string RouteFlowRequestJson(string action, string planJson, string operationId, string runId,
            string expectedPlanHash = "", string hashFormat = "", string flowGeneration = null, bool omitJUnit = false)
        {
            RequireMainThread();
            var request = new FlowRequest { planJson = planJson, operationId = operationId, runId = runId,
                expectedPlanHash = expectedPlanHash, hashFormat = hashFormat, flowGeneration = flowGeneration ?? CurrentResetGeneration, omitJUnit = omitJUnit };
            switch (action)
            {
                case "intent_begin":
                case "intent_end": return FlowIntentJson(action, operationId, flowGeneration);
                case "validate": return ValidateFlowJson(planJson);
                case "admission":
                    var admission = AdmitFlowPlan(request, out _);
                    FlowJournal.Record(operationId, "admission.result", JsonUtility.ToJson(admission), admission.ok ? "INFO" : "ERROR");
                    return JsonUtility.ToJson(admission);
                case "start": return StartFlowJson(request);
                case "state": return SuiteStateJson(runId, operationId);
                case "cancel": return CancelSuiteJson(runId, operationId);
                case "artifacts": return SuiteArtifactsJson(runId, operationId);
                default: throw new ArgumentException("FLOW_ROUTE_UNSUPPORTED", nameof(action));
            }
        }
        private void RegisterFlowExecutionCommands()
        {
            RegisterFlowControlCommands();
            RegisterFlowManagementCommands();
            const string catalogRoute = "automation.flow.catalog";
            _bridge.Router.Register(UPilotCommandRouter.FlowStepDescriptor(catalogRoute, "catalog"), async (id, json, token) => {
                var observation = await _bridge.ObserveCommandOnMainThreadAsync(catalogRoute,
                    () => TestsCatalogAsync(token), token);
                var result = await observation;
                token.ThrowIfCancellationRequested();
                await _bridge.SendResultAsync(id, catalogRoute, result, token);
            });
            foreach (string action in new[] { "admission", "start", "state", "cancel", "artifacts", "intent_begin", "intent_end" })
            {
                string route = "automation.flow." + action;
                _bridge.Router.Register(UPilotCommandRouter.FlowStepDescriptor(route, action), async (id, json, token) => {
                    try
                    {
                        token.ThrowIfCancellationRequested();
                        var request = JsonUtility.FromJson<FlowMessage>(json)?.payload ?? new FlowRequest();
                        string result = await _bridge.ObserveCommandOnMainThreadAsync(route,
                            () => {
                                if (action == "start" || action == "admission" || action == "cancel")
                                    FlowJournal.Record(string.IsNullOrEmpty(request.operationId) ? id : request.operationId,
                                        "mcp." + action, "MCP Bridge 请求=" + id, source: "MCP");
                                using (FlowServiceBinding.RequireService<IFlowFixtureInvocationServices>().SuppressInvocation())
                                    return RouteFlowRequestJson(action, request.planJson, action == "admission" && string.IsNullOrEmpty(request.operationId) ? id : request.operationId, request.runId,
                                        request.expectedPlanHash, request.hashFormat, request.flowGeneration ?? "");
                            }, token);
                        token.ThrowIfCancellationRequested();
                        if (action == "intent_begin" || action == "intent_end") await _bridge.SendResultAsync(id, route, JsonUtility.FromJson<FlowIntentReply>(result), token);
                        else if (action == "admission") await _bridge.SendResultAsync(id, route, JsonUtility.FromJson<AdmissionResult>(result), token);
                        else if (action == "cancel") await _bridge.SendResultAsync(id, route, JsonUtility.FromJson<StopReply>(result), token);
                        else if (action == "artifacts") await _bridge.SendResultAsync(id, route, JsonUtility.FromJson<SuiteArtifactSet>(result), token);
                        else if (FlowSchemaApi.Property(FlowStepJsonCodec.ParseObject(result), "started")?.Value == "false")
                            await _bridge.SendResultAsync(id, route, JsonUtility.FromJson<StateResult>(result), token);
                        else await _bridge.SendResultAsync(id, route, JsonUtility.FromJson<SuiteStateResult>(result), token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        await _bridge.SendResultAsync(id, route, new StateResult { ok = false, started = false,
                            terminal = true, status = "Aborted", code = "FLOW_HARD_RESET", error = "FLOW_HARD_RESET" }, token);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (UPilotBridge.CommandObservationRejectedException error)
                    {
                        await _bridge.SendErrorAsync(id, error.Code, error.Message, token, route,
                            new ErrorDetailPayload { stage = "queued_execution", outcome = "not_executed",
                                commandSubmitted = false, sideEffectsMayHaveOccurred = false });
                    }
                    catch (Exception error)
                    {
                        await _bridge.SendErrorAsync(id, "FLOW_REQUEST_FAILED", error.Message, token, route, errorDetail: null, exception: error);
                    }
                });
            }
        }
    }
}
