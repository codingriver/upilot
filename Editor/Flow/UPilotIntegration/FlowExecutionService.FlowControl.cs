using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;
namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        [Serializable] private sealed class FlowControlRequest
        { public string runId, operationId, commandId, command; }
        [Serializable] private sealed class FlowControlMessage { public FlowControlRequest payload; }
        [Serializable] private sealed class FlowControlResult
        {
            public bool ok = true, pendingCommit, terminal;
            public string runId, operationId, commandId, mode, commitId, grantId, grantedOccurrenceId, lastCommandId, lastCommandKind, pauseTimeoutPolicy;
            public long revision, deadlineUtcMs, pausedAtUtcMs, pauseDeadlineUtcMs;
            public string[] commandIds = Array.Empty<string>();
        }
        /// <summary>Submit once with control frozen in the original acceptance parent.</summary>
        public static string StartControlledFlowJson(string operationId, string planJson, string expectedPlanHash,
            string hashFormat, string initialCommandId, string initialControl)
        {
            RequireMainThread();
            return StartFlowJson(new FlowRequest { flowGeneration = CurrentResetGeneration, operationId = operationId, planJson = planJson,
                expectedPlanHash = expectedPlanHash, hashFormat = hashFormat,
                initialCommandId = initialCommandId, initialControl = initialControl });
        }
        /// <summary>Commit one identity-bound control command in the existing owner's original budget.</summary>
        public static string ControlFlowJson(string runId, string operationId, string commandId, string command)
        {
            RequireMainThread();
            if (!ReceiptMatches(s_executor?.StartReceipt, runId, operationId)) throw new InvalidOperationException("FLOW_CONTROL_ORIGINAL_OWNER_REQUIRED");
            if (!Enum.TryParse(command, false, out FlowControlCommandKind kind) || !Enum.IsDefined(typeof(FlowControlCommandKind), kind))
                throw new ArgumentException("FLOW_V2_CONTROL_INVALID", nameof(command));
            if (!(s_executor.CoreExecutor is IFlowV2Executor owner)) throw new InvalidOperationException("FLOW_V2_CONTROL_UNSUPPORTED");
            try
            {
                var receipt = owner.RequestControl(commandId, kind);
                var result = ReadControl(runId, operationId);
                result.commandId = receipt.CommandId; result.pendingCommit = receipt.PendingCommit;
                return JsonUtility.ToJson(result);
            }
            finally { RefreshUpdateSubscription(); }
        }
        /// <summary>Read the original owner's committed control snapshot; never implies command adoption.</summary>
        public static string FlowControlStateJson(string runId, string operationId) => JsonUtility.ToJson(ReadControl(runId, operationId));
        private static FlowControlResult ReadControl(string runId, string operationId)
        {
            RequireMainThread();
            var state = (s_executor?.CoreExecutor as IFlowControlSnapshotSource)?.ReadControlSnapshot(runId, operationId);
            if (state == null) throw new InvalidOperationException("FLOW_CONTROL_ORIGINAL_OWNER_REQUIRED");
            return new FlowControlResult { runId = state.SuiteRunId, operationId = state.OperationId,
                mode = state.Mode, commitId = state.CommitId, revision = state.Revision, deadlineUtcMs = state.DeadlineUtcMs,
                grantId = state.GrantId, grantedOccurrenceId = state.GrantedOccurrenceId,
                commandIds = state.CommandIds.ToArray(), terminal = state.Terminal,
                lastCommandId = state.LastCommandId, lastCommandKind = state.LastCommandKind,
                pausedAtUtcMs = state.PausedAtUtcMs, pauseDeadlineUtcMs = state.PauseDeadlineUtcMs, pauseTimeoutPolicy = state.PauseTimeoutPolicy };
        }
        private void RegisterFlowControlCommands()
        {
            foreach (string action in new[] { "control", "control_state" })
            {
                string route = "automation.flow." + action;
                _bridge.Router.Register(new CommandDescriptor(route, category: "automation", idempotent: action == "control_state",
                    destructive: action == "control", playModePolicy: "allowed"), async (id, json, token) => {
                    try
                    {
                        var request = JsonUtility.FromJson<FlowControlMessage>(json)?.payload ?? new FlowControlRequest();
                        string response = await _bridge.ObserveCommandOnMainThreadAsync(route,
                            () => action == "control" ? ControlFlowJson(request.runId, request.operationId, request.commandId, request.command)
                                : FlowControlStateJson(request.runId, request.operationId), token);
                        await _bridge.SendResultAsync(id, route, JsonUtility.FromJson<FlowControlResult>(response), token);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (UPilotBridge.CommandObservationRejectedException error)
                    {
                        await _bridge.SendErrorAsync(id, error.Code, error.Message, token, route,
                            new ErrorDetailPayload { stage = "queued_execution", outcome = "not_executed",
                                commandSubmitted = false, sideEffectsMayHaveOccurred = false });
                    }
                    catch (Exception error)
                    { await _bridge.SendErrorAsync(id, "FLOW_CONTROL_FAILED", error.Message, token, route, errorDetail: null, exception: error); }
                });
            }
        }
    }
}
