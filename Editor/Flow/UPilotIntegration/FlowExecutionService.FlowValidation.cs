using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        [Serializable] internal sealed class FlowValidationDiagnostic : FlowSourceDiagnostic { }

        [Serializable] internal sealed class FlowValidationSelectionBudget
        {
            public string selectionId, caseId;
            public long worstCaseMs;
        }

        [Serializable] internal sealed class FlowValidationBudget
        {
            public string source = "Core";
            public bool complete;
            public long totalMs, worstCaseMs;
            public FlowValidationSelectionBudget[] selection = Array.Empty<FlowValidationSelectionBudget>();
        }

        [Serializable] internal sealed class FlowValidationExecutorObservation
        {
            public bool executionBlocked;
            public int isolatedWorkPending;
            public string ownerId = "", operationId = "", status = "", blockingFaultId = "", blockingReason = "";
        }

        [Serializable] internal sealed class FlowValidationResult
        {
            public bool ok, started, executionSupported;
            public bool argumentsComplete;
            public FlowDeferredArgumentCheck[] deferredChecks = Array.Empty<FlowDeferredArgumentCheck>();
            public int schemaVersion = 2;
            public double budgetSeconds;
            public double operationTimeoutSeconds;
            public string hashFormat = "", planHash = "", canonicalJson = "", executionRejectionCode = "";
            // Detached current-owner observations; static validity never grants future admission.
            public long executionObservedAtUtcMs;
            public FlowHandoffDiagnostic currentHandoff;
            public FlowValidationExecutorObservation currentResponsibility;
            public FlowValidationBudget budgetPreview = new();
            public FlowValidationDiagnostic[] diagnostics = Array.Empty<FlowValidationDiagnostic>();
        }

        /// <summary>Static v2 preview only; does not reserve, accept or start executor work.</summary>
        public static string ValidateFlowJson(string planJson)
        {
            RequireMainThread();
            string requestId = "flow-validate-" + Guid.NewGuid().ToString("N");
            FlowJournal.Record(requestId, "validation.started", "C# 入口，仅校验，不执行");
            var result = ValidateFlowPlan(planJson, Registry.CoreRegistry, out var plan);
            JournalValidation(requestId, result, plan);
            return JsonUtility.ToJson(result);
        }

        internal static void JournalValidation(string requestId, FlowValidationResult result, FlowPlan plan)
        {
            FlowJournal.Record(requestId, "validation.completed", "校验=" + (result.ok ? "通过" : "失败")
                + "；执行能力=" + result.executionSupported + "；待运行时检查=" + result.deferredChecks.Length
                + "；计划=" + result.planHash + "；拒绝原因=" + result.executionRejectionCode, result.ok ? "INFO" : "ERROR");
            foreach (var item in result.diagnostics)
                FlowJournal.Record(requestId, "validation.check", JsonUtility.ToJson(item),
                    item.severity == "error" ? "ERROR" : item.severity == "warning" ? "WARNING" : "DEBUG");
            foreach (var item in result.deferredChecks) FlowJournal.Record(requestId, "validation.deferred", JsonUtility.ToJson(item));
            if (result.ok && plan != null) FlowJournal.ValidatedPlan(requestId, plan, result.deferredChecks);
        }

        internal static FlowValidationResult ValidateFlowPlan(string planJson, IFlowStepRegistry registry) =>
            ValidateFlowPlan(planJson, registry, out _);

        internal static FlowValidationResult ValidateFlowPlan(string planJson, IFlowStepRegistry registry, out FlowPlan compiledPlan)
        {
            compiledPlan = null;
            RequireMainThread();
            if (registry == null) throw new ArgumentNullException(nameof(registry));
            var host = new FlowUnityV2PlanValidationHost();
            var compiled = FlowServiceBinding.RequireService<IFlowPlanCompilerService>()
                .Compile(new FlowPlanRequest(planJson ?? ""), registry, host);
            var result = DescribeFlowCompilation(compiled, host);
            AttachFlowSourceLocations(result, planJson);
            var executor = s_executor?.CoreExecutor;
            if (executor != null)
            {
                result.currentHandoff = (executor as IFlowHandoffDiagnostics)?.GetHandoffDiagnostic();
                var responsibility = (executor as IFlowResponsibilityDiagnostics)?.GetResponsibilitySnapshot();
                if (responsibility != null)
                    result.currentResponsibility = new FlowValidationExecutorObservation {
                        executionBlocked = responsibility.executionBlocked,
                        isolatedWorkPending = responsibility.isolatedWorkPending,
                        ownerId = responsibility.executor?.ownerId ?? "",
                        operationId = responsibility.executor?.operationId ?? "",
                        status = responsibility.executor?.status ?? "",
                        blockingFaultId = responsibility.blockingFaultId,
                        blockingReason = responsibility.blockingReason,
                    };
                result.executionObservedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            compiledPlan = compiled.Ok ? compiled.Plan : null;
            return result;
        }

        // Shared projection only. The compiler is called once by its original caller.
        internal static FlowValidationResult DescribeFlowCompilation(FlowCompileResult compiled,
            FlowUnityV2PlanValidationHost host)
        {
            RequireMainThread();
            var result = new FlowValidationResult {
                ok = compiled.Ok,
                argumentsComplete = compiled.Ok && compiled.DeferredChecks.Count == 0,
                deferredChecks = compiled.DeferredChecks.ToArray(),
                diagnostics = compiled.Diagnostics.Select(item => new FlowValidationDiagnostic {
                    code = item.Code, path = item.Path, message = item.Message, severity = item.Severity,
                    stage = item.Stage, caseId = item.CaseId, selectionId = item.SelectionId,
                    nodeId = item.NodeId, stepId = item.StepId, argumentPath = item.ArgumentPath,
                    valueOrigin = item.ValueOrigin,
                }).ToArray(),
            };
            if (!compiled.Ok)
            {
                // Unexpected callback/parser exceptions were already logged by the original host.
                // Expected compiler rejections must also reach the visible diagnostics sink.
                var first = result.diagnostics.FirstOrDefault(item => item.severity == "error");
                if ((!ReferenceEquals(host.ReportedException, compiled.Exception) || compiled.Exception == null)
                    && !host.HasReportedArgument(first?.nodeId, first?.code))
                {
                    Logger.ReportFailure("FLOW", "Plan validation rejected: "
                        + (first?.code ?? "FLOW_PLAN_INVALID") + " at " + first?.path
                        + " / " + first?.selectionId + " / " + first?.stepId + ": " + first?.message,
                        compiled.Exception, scope: "validation/" + Guid.NewGuid().ToString("N"), terminal: true);
                }
                return result;
            }
            var plan = compiled.Plan;
            result.executionRejectionCode = FlowExecutionRejection(plan);
            result.executionSupported = string.IsNullOrEmpty(result.executionRejectionCode);
            result.budgetSeconds = plan.TotalBudgetMs / 1000d;
            result.operationTimeoutSeconds = Math.Max(result.budgetSeconds, plan.RuntimeTimeouts.operationMs / 1000d);
            result.hashFormat = plan.HashFormat;
            result.planHash = plan.PlanHash;
            result.canonicalJson = plan.CanonicalJson;
            result.budgetPreview = new FlowValidationBudget {
                complete = true, totalMs = plan.TotalBudgetMs, worstCaseMs = plan.WorstCaseMs,
                selection = plan.Suite.Selection.Select(item => new FlowValidationSelectionBudget {
                    selectionId = item.SelectionId, caseId = item.CaseId, worstCaseMs = item.WorstCaseMs,
                }).ToArray(),
            };
            return result;
        }

        private void RegisterFlowValidationCommands()
        {
            const string route = "automation.flow.validate";
            _bridge.Router.Register(UPilotCommandRouter.FlowStepDescriptor(route, "validate"), HandleFlowValidation);
            RegisterFlowExecutionCommands();
            RegisterFlowYamlImportCommands();
            RegisterFlowSourceValidationCommand();
        }

        private async Task HandleFlowValidation(string id, string json, CancellationToken token)
        {
            const string route = "automation.flow.validate";
            try
            {
                token.ThrowIfCancellationRequested();
                var request = JsonUtility.FromJson<Message>(json)?.payload ?? new Request();
                var result = await _bridge.ObserveCommandOnMainThreadAsync(route,
                    () => {
                        FlowJournal.Record(id, "validation.started", "MCP Bridge 校验入口，不执行", source: "MCP");
                        var validated = ValidateFlowPlan(request.planJson, Registry.CoreRegistry, out var plan);
                        JournalValidation(id, validated, plan);
                        return validated;
                    }, token);
                token.ThrowIfCancellationRequested();
                await _bridge.SendResultAsync(id, route, result, token);
            }
            // Original-token cancellation and revoked original origins belong to the Router's
            // existing cancellation boundary, including revocation before token cancellation.
            catch (OperationCanceledException) { throw; }
            catch (UPilotBridge.CommandObservationRejectedException ex)
            {
                await _bridge.SendErrorAsync(id, ex.Code, ex.Message, token, route,
                    new ErrorDetailPayload { stage = "queued_execution", outcome = "not_executed",
                        commandSubmitted = false, sideEffectsMayHaveOccurred = false });
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "FLOW_VALIDATION_REQUEST_FAILED", ex.Message, token, route,
                    errorDetail: null, exception: ex);
            }
        }
    }
}
