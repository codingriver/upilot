// SPDX-License-Identifier: MIT
using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable] public sealed class UPilotUiTraceStartMessage { public UPilotUiTraceRequest payload; }
    [Serializable] public sealed class UPilotUiTraceStopMessage { public UPilotUiTraceStopPayload payload; }
    [Serializable] public sealed class UPilotUiTraceStopPayload { public string diagnosticSessionId; }
    [Serializable] public sealed class UPilotUiTraceResult { public bool ok = true; public UPilotUiTraceSnapshot diagnostic; }

    public sealed partial class UPilotMonoHookTracingMcpService
    {
        private Task HandleUiStartAsync(string id, string json, CancellationToken token)
        {
            return RunOnMainThread(id, "monohook.tracing.ui.start", () =>
            {
                var request = ParseUiRequest(json);
                var lifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime;
                if (string.IsNullOrEmpty(request.expectedServiceLifetime) || request.expectedServiceLifetime != lifetime)
                    throw new InvalidOperationException("UI_TRACE_LIFETIME_MISMATCH: refresh tracing status and pass serviceLifetime.");
                var diagnostic = _controller.StartUiDiagnostic(request);
                return new UPilotUiTraceResult { ok = diagnostic.state != "failed" && diagnostic.state != "release_failed", diagnostic = diagnostic };
            }, token);
        }

        internal static UPilotUiTraceRequest ParseUiRequest(string json)
        {
            var message = new UPilotUiTraceStartMessage { payload = new UPilotUiTraceRequest() };
            JsonUtility.FromJsonOverwrite(json, message);
            return message.payload ?? throw new ArgumentException("UI trace start payload is required.");
        }

        private Task HandleUiStopAsync(string id, string json, CancellationToken token)
        {
            return RunOnMainThread(id, "monohook.tracing.ui.stop", () =>
            {
                var idToStop = JsonUtility.FromJson<UPilotUiTraceStopMessage>(json)?.payload?.diagnosticSessionId;
                var diagnostic = _controller.StopUiDiagnostic(idToStop);
                return new UPilotUiTraceResult { ok = diagnostic.state != "failed" && diagnostic.state != "release_failed", diagnostic = diagnostic };
            }, token);
        }
    }
}
