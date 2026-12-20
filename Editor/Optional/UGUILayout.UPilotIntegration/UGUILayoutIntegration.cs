// SPDX-License-Identifier: MIT
using System;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Lifecycle;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.UGUILayout
{
    [Serializable] internal sealed class LayoutMessage { public LayoutRequest payload; }
    [Serializable] internal sealed class LayoutApplyMessage { public LayoutApplyRequest payload; }
    public sealed class UGUILayoutIntegration : IUPilotEditorExtension
    {
        private UPilotBridge bridge;
        public string Id => "ugui-layout";
        public UGUILayoutIntegration()
        {
            UGUILayoutRuntime.AdmissionFailure = AdmissionFailure;
            UGUILayoutRuntime.RuntimeObservationAllowed = () => UStatusService.Current == UStatus.PlayModeIdle || UStatusService.Current == UStatus.PlayModePausedIdle;
            UGUILayoutRuntime.DefaultCaptureDirectory = () => UPilotOutputPaths.UGUILayoutReports;
            UGUILayoutRuntime.CaptureOwnerGuard = () =>
            {
                string lifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime;
                return () => { if (UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime != lifetime) throw new InvalidOperationException("UGUI_SERVICE_LIFETIME_CHANGED"); };
            };
            UGUILayoutRuntime.FlowOwnerGuard = (runId, instanceId) =>
            {
                var authorization = UPilotEditorWorkAdmission.CaptureFlowAuthorization(runId, instanceId);
                return authorization.RequireNoOtherHostWork;
            };
            UGUILayoutRuntime.FlowResourceReleaseGuard = UPilotEditorWorkAdmission.CaptureFlowResourceRelease;
        }
        public EditorExtensionSnapshot Observe() => new EditorExtensionSnapshot(Id, true, true, UGUILayoutRuntime.Enabled, UGUILayoutRuntime.Busy,
            UGUILayoutRuntime.Busy, false, UGUILayoutRuntime.CurrentOperationId, UGUILayoutRuntime.Busy ? "working" : UGUILayoutRuntime.Enabled ? "enabled" : "disabled");
        public void SetEnabled(bool value) => UGUILayoutRuntime.SetEnabled(value);
        public void Open() => UGUILayoutWindow.Open();
        public void Shutdown() => UGUILayoutRuntime.Shutdown();
        private static string AdmissionFailure()
        {
            var status = UStatusService.Current;
            if (status != UStatus.EditModeIdle && status != UStatus.EditModePausedIdle) return "StableEditModeRequired:" + status;
            var host = UPilotEditorWorkAdmission.ObserveHostWork(); return !host.Known || host.Busy ? "HostWorkUnavailable:" + host.Reason : "";
        }
        public void RegisterCommands(UPilotBridge value)
        {
            bridge = value;
            Register("ugui.layout.catalog", false, r => Task.FromResult(UGUILayoutRuntime.Catalog()), true);
            Register("ugui.layout.inspect", false, r => Task.FromResult(UGUILayoutRuntime.Inspect(r.targets)), true);
            Register("ugui.layout.preview", false, async r => { if (r.operation.StartsWith("document.", StringComparison.Ordinal) || r.operation.StartsWith("reference.", StringComparison.Ordinal)) throw new ArgumentException("UGUI_OPERATION_FAMILY_MISMATCH"); return await UGUILayoutRuntime.PreviewAsync(r); });
            RegisterApply("ugui.layout.apply");
            Register("ugui.layout.status", false, r => Task.FromResult(UGUILayoutRuntime.Status(r.requestId)), true);
            Register("ugui.document.query", false, r => Task.FromResult(UGUILayoutRuntime.QueryDocuments(r.parameters.assetPath, r.parameters.offset, r.parameters.pageSize)), true);
            Register("ugui.document.preview", false, async r => { RequirePrefix(r, "document."); return await UGUILayoutRuntime.PreviewAsync(r); });
            RegisterApply("ugui.document.apply");
            Register("ugui.reference.query", false, r => Task.FromResult(UGUILayoutRuntime.QueryReferences(r.parameters.documentId)), true);
            Register("ugui.reference.preview", false, async r => { RequirePrefix(r, "reference."); return await UGUILayoutRuntime.PreviewAsync(r); });
            RegisterApply("ugui.reference.apply");
            Register("ugui.runtime_patch.baseline", true, r => Task.FromResult(UGUILayoutRuntime.SubmitRuntimePatchRequest(r, false)));
            Register("ugui.runtime_patch.capture", true, r => Task.FromResult(UGUILayoutRuntime.SubmitRuntimePatchRequest(r, true)), true);
            Register("ugui.runtime_patch.status", false, r => Task.FromResult(UGUILayoutRuntime.RuntimePatchStatus()), true);
            Register("ugui.capture.start", true, r => Task.FromResult(UGUILayoutRuntime.StartCapture(r)));
            Register("ugui.capture.status", false, r => Task.FromResult(UGUILayoutRuntime.CaptureStatus(r.requestId)), true);
            Register("ugui.capture.cancel", true, r => Task.FromResult(UGUILayoutRuntime.CancelCapture(r.requestId)), true);
        }
        private static string OneTarget(LayoutRequest request) => request.targets != null && request.targets.Length == 1 ? request.targets[0] : throw new ArgumentException("UGUI_ONE_TARGET_REQUIRED");
        private static void RequirePrefix(LayoutRequest request, string prefix) { if (request.operation == null || !request.operation.StartsWith(prefix, StringComparison.Ordinal)) throw new ArgumentException("UGUI_OPERATION_FAMILY_MISMATCH"); }
        private void RequireLifetime(string expected)
        {
            if (string.IsNullOrEmpty(expected) || bridge.AuthenticatedServerLifecycleId != expected) throw new InvalidOperationException("SERVER_LIFECYCLE_MISMATCH");
        }
        private void Register<T>(string route, bool write, Func<LayoutRequest, Task<T>> action, bool play = false)
        {
            bridge.Router.Register(new CommandDescriptor(route, "ugui-layout", idempotent: !write, destructive: write, playModePolicy: play ? "allowed" : "edit_mode", feature: "ugui-layout"),
                (id, json, token) => Respond(id, route, token, () => {
                    var payload = JsonUtility.FromJson<LayoutMessage>(json)?.payload ?? new LayoutRequest(); payload.parameters = payload.parameters ?? new LayoutParameters();
                    if (write) RequireLifetime(payload.expectedServerLifecycleId);
                    return action(payload);
                }));
        }
        private void RegisterApply(string route)
        {
            bridge.Router.Register(new CommandDescriptor(route, "ugui-layout", idempotent: false, destructive: true, playModePolicy: "edit_mode", feature: "ugui-layout"),
                (id, json, token) => Respond(id, route, token, async () => { var payload = JsonUtility.FromJson<LayoutApplyMessage>(json)?.payload ?? throw new ArgumentException("UGUI_APPLY_REQUIRED"); RequireLifetime(payload.expectedServerLifecycleId); return await UGUILayoutRuntime.ApplyAsync(payload, route.Split('.')[1]); }));
        }
        private async Task Respond<T>(string id, string route, CancellationToken token, Func<Task<T>> action)
        {
            try { var result = await OnMain(id, action, token); await bridge.SendResultAsync(id, route, result, token); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { await bridge.SendErrorAsync(id, "UGUI_LAYOUT_FAILED", ex.Message, token, route, errorDetail: null, exception: ex); }
        }
        private Task<T> OnMain<T>(string id, Func<Task<T>> action, CancellationToken token)
        {
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var registration = token.Register(() => completion.TrySetCanceled());
            bridge.EnqueueTracked(id, () => {
                if (completion.Task.IsCompleted) { registration.Dispose(); return; }
                _ = Execute();
            }, reason => { registration.Dispose(); completion.TrySetException(new InvalidOperationException("UGUI_ADMISSION_REVOKED:" + reason)); });
            return completion.Task;
            async Task Execute()
            {
                try { completion.TrySetResult(await action()); }
                catch (Exception ex) { completion.TrySetException(ex); }
                finally { registration.Dispose(); }
            }
        }
    }
    [InitializeOnLoad] internal static class UGUILayoutBootstrap
    {
        private static UGUILayoutIntegration module;
        private static IDisposable registration, lifecycle;
        static UGUILayoutBootstrap()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            try
            {
                module = new UGUILayoutIntegration(); registration = UPilotEditorExtensions.Register(module);
                lifecycle = UPilotMcpServerManager.Instance.SubscribeLifecycle(Changed, out _);
                EditorApplication.delayCall += Register;
                AssemblyReloadEvents.beforeAssemblyReload += Dispose;
            }
            catch (Exception ex) { CodingRiver.UPilot.Logger.LogException(ex); }
        }
        private static void Register() => module?.RegisterCommands(UPilotBridge.Instance);
        private static void Changed(LifecycleChanged change) { if (change.Snapshot.State == LifecycleState.Ready) Register(); }
        private static void Dispose() { EditorApplication.delayCall -= Register; registration?.Dispose(); lifecycle?.Dispose(); }
    }
}
