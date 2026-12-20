using System;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        [Serializable] private sealed class FlowManagementRequest
        {
            public string batchId = "", runId = "", detailLevel = "summary", reason;
            public FlowResetTarget expected;
        }
        [Serializable] private sealed class FlowManagementMessage { public FlowManagementRequest payload; }
        [Serializable] internal sealed class FlowResetResourceError { public string stage, exceptionType, message; }

        internal static void RequireResetTarget(FlowResetTarget expected, FlowResetTarget current)
        {
            if (expected == null || string.IsNullOrWhiteSpace(expected.projectPath) || string.IsNullOrWhiteSpace(expected.serviceLifecycleId)
                || string.IsNullOrWhiteSpace(expected.generation) || expected.batchId == null || expected.suiteRunId == null || expected.pendingIntentIds == null)
                throw new ArgumentException("FLOW_RESET_TARGET_REQUIRED");
            // Compare the original returned identity, not a newly allocated confirmation token.
            if (expected.projectPath != current.projectPath || expected.serviceLifecycleId != current.serviceLifecycleId
                || expected.generation != current.generation || expected.batchId != current.batchId || expected.suiteRunId != current.suiteRunId
                || !expected.pendingIntentIds.OrderBy(id => id, StringComparer.Ordinal).SequenceEqual(current.pendingIntentIds))
                throw new InvalidOperationException("FLOW_RESET_TARGET_MISMATCH");
        }
        internal static StopReply ResetExpectedFlows(FlowResetTarget expected, string reason)
        {
            RequireMainThread();
            if (string.IsNullOrWhiteSpace(reason) || reason.Length > 512) throw new ArgumentException("FLOW_RESET_REASON_REQUIRED");
            RequireResetTarget(expected, ReadResetTarget());
            FlowJournal.Record(expected.batchId != "" ? expected.batchId : expected.suiteRunId,
                "mcp.reset", reason, source: "MCP");
            return HardResetAllFlows();
        }
        private void RegisterFlowManagementCommands()
        {
            foreach (string action in new[] { "status", "reset" })
            {
                string route = "automation.flow." + action;
                _bridge.Router.Register(new CommandDescriptor(route, category: "automation", idempotent: action == "status",
                    destructive: action == "reset", playModePolicy: "allowed"), async (id, json, token) => {
                    try
                    {
                        var request = JsonUtility.FromJson<FlowManagementMessage>(json)?.payload ?? new FlowManagementRequest();
                        if (action == "status")
                        {
                            var result = await _bridge.ObserveCommandOnMainThreadAsync(route,
                                () => ReadFlowStatus(request.batchId, request.runId, request.detailLevel), token);
                            await _bridge.SendResultAsync(id, route, result, token);
                        }
                        else
                        {
                            var result = await _bridge.ObserveCommandOnMainThreadAsync(route,
                                () => ResetExpectedFlows(request.expected, request.reason), token);
                            await _bridge.SendResultAsync(id, route, result, token);
                        }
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
                        string code = error.Message == "FLOW_STATUS_TARGET_MISMATCH" || error.Message == "FLOW_STATUS_DETAIL_INVALID"
                            || error.Message == "FLOW_RESET_TARGET_REQUIRED" || error.Message == "FLOW_RESET_TARGET_MISMATCH"
                            || error.Message == "FLOW_RESET_REASON_REQUIRED" ? error.Message : "FLOW_MANAGEMENT_FAILED";
                        await _bridge.SendErrorAsync(id, code, error.Message, token, route, errorDetail: null, exception: error);
                    }
                });
            }
        }
    }
}
