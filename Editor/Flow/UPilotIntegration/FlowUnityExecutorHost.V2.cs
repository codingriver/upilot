using System;
using System.Globalization;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed partial class FlowUnityExecutorHost : IFlowStorageWakeHost
    {
        internal Action StorageReady;
        private static readonly Func<EditorApplication.CallbackFunction, double, Action> ScheduleStorageWake = BindStorageWake();

        private static Func<EditorApplication.CallbackFunction, double, Action> BindStorageWake()
        {
            // Unity's one-shot tick signal is thread-safe and does not request a PlayerLoop,
            // change interaction settings or steal focus. Bind only this exact signature.
            var method = typeof(EditorApplication).GetMethod("CallDelayed",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic,
                null, new[] { typeof(EditorApplication.CallbackFunction), typeof(double) }, null);
            if (method == null || method.ReturnType != typeof(Action)) return null;
            try { return (Func<EditorApplication.CallbackFunction, double, Action>)method.CreateDelegate(
                typeof(Func<EditorApplication.CallbackFunction, double, Action>)); }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); return null; }
        }

        private static Action<Action> CaptureStoragePost(System.Threading.SynchronizationContext context,
            Func<EditorApplication.CallbackFunction, double, Action> schedule)
        {
            if (schedule != null) return callback => schedule(callback.Invoke, 0);
            return context == null ? null : callback => context.Post(_ => callback(), null);
        }

        public Action CaptureStorageWake(Func<bool> originalWorkPending)
        {
            RequireMainThread();
            if (originalWorkPending == null) throw new ArgumentNullException(nameof(originalWorkPending));
            return CreateStorageWake(originalWorkPending,
                CaptureStoragePost(System.Threading.SynchronizationContext.Current, ScheduleStorageWake));
        }

        private Action CreateStorageWake(Func<bool> originalWorkPending, Action<Action> post)
        {
            // Unsupported Editors fall back to their captured context or normal update.
            if (post == null || StorageReady == null) return null;
            int queued = 0;
            return () => {
                if (System.Threading.Interlocked.Exchange(ref queued, 1) != 0) return;
                try
                {
                    post(() => {
                        System.Threading.Interlocked.Exchange(ref queued, 0);
                        RequireMainThread();
                        if (originalWorkPending()) StorageReady?.Invoke();
                    });
                }
                catch { System.Threading.Interlocked.Exchange(ref queued, 0); throw; }
            };
        }
        [Serializable] internal sealed class ExecutionSettings
        {
            public string unsavedScenePolicy = "block";
            public bool flowPerformanceDetails;
            public string projectLogLevel = "Info";
            public UPilotAutomationAuthorizationConfig agentAuthorization = new UPilotAutomationAuthorizationConfig();
        }
        public string CaptureExecutionSettingsJson()
        {
            var current = UPilotUserPreferences.Current;
            return JsonUtility.ToJson(new ExecutionSettings {
                flowPerformanceDetails = UPilotFlowProjectSettings.instance.PerformanceDetails,
                projectLogLevel = UPilotProjectConfig.ProjectLogLevel,
                unsavedScenePolicy = current.UnsavedScenePolicy, agentAuthorization = current.AgentAuthorization
            });
        }
        internal void ReleaseMethodTimingOnDispose(bool domainReload=false) => (_nativeResources as FlowUnityNativeResources)?.ReleaseMethodTimingOnDispose(domainReload);
        internal void ReleaseHardResetResources() => (NativeResources as FlowUnityNativeResources)?.ReleaseHardResetResources();
        private IFlowV2NativeResources _nativeResources;
        public IFlowV2NativeResources NativeResources => _nativeResources ??= new FlowUnityNativeResources(_gizmos, ProjectRoot, EditorIdentity);
        public string CheckAcceptedPlanAdmission(IFlowExecutor executor, FlowPlan plan)
        {
            var result = CheckAcceptedPlanAdmissionResult(executor, plan);
            return result.ok ? null : result.code;
        }
        internal FlowExecutionService.AdmissionResult CheckAcceptedPlanAdmissionResult(IFlowExecutor executor, FlowPlan plan)
        {
            var result = FlowExecutionService.CheckAcceptedPlanAdmissionResult(executor, plan);
            if (!result.ok || plan.Suite.FixtureGroups.Count == 0) return result;
            string rejection = FlowServiceBinding.RequireService<IFlowFixtureCapabilityServices>().CheckPlan(plan, EditorIdentity);
            if (!string.IsNullOrEmpty(rejection)) { result.ok = false; result.code = rejection; result.message = rejection; }
            return result;
        }
        public string CheckAcceptedObservationAdmission(IFlowExecutor executor, FlowPlan plan) =>
            FlowExecutionService.CheckAcceptedObservationAdmission(executor, plan);
        public string CheckAcceptedRestoreAdmission(IFlowExecutor executor, FlowPlan plan,
            string expectedServiceLifetime, out bool pending) =>
            FlowExecutionService.CheckAcceptedRestoreAdmission(executor, plan, expectedServiceLifetime, out pending);
        public string CheckAcceptedActionAdmission(IFlowExecutor executor, FlowAction action, FlowStepMetadata metadata, bool restoring) =>
            FlowExecutionService.CheckAcceptedActionAdmission(action, metadata, restoring);

        public Func<bool> CaptureWorkerEligibility(string serviceLifecycleId, string editorIdentity)
        {
            FlowExecutionService.RequireMainThread();
            bool editorMatches = string.Equals(EditorIdentity, editorIdentity, StringComparison.Ordinal);
            string expectedLifetime = serviceLifecycleId;
            return () => _resetEligible() && editorMatches && !string.IsNullOrEmpty(expectedLifetime)
                && string.Equals(UPilotServiceLifetime.Id, expectedLifetime, StringComparison.Ordinal);
        }

        private static readonly string[] V2FenceStrings = {
            "suiteRunId", "operationId", "serviceLifecycleId", "editorIdentity", "commitId", "predecessorCommitId",
            "storageWorkId", "storagePhase", "storePath", "planHash", "predecessorSha256", "preparedSha256", "workerIdentity", "terminationReceiptId",
            "callbackClaimId", "callbackCommitId", "callbackOccurrenceId", "callbackPurpose", "phaseTicketId", "errorCode", "detail" };
        private static readonly string[] V2FenceIntegers = { "storageFormatVersion", "phaseProtocolVersion", "revision", "deadlineUtcMs", "preparedByteCount", "predecessorByteCount" };
        private static readonly string[] V2FenceBooleans = { "storagePending", "writeDispatched", "storageFailed", "callbackDispatched", "predecessorExists", "prepareDispatched", "writePermitted" };
        // One bounded, strictly decoded JSON value per Host. This is not a Session or
        // admission cache: the owner still reads current bytes and checks every fence.
        // Keep all extension DTOs detached, including their NonSerialized public fields.
        private string _decodedFenceJson;
        private FlowV2SessionFence _decodedFence;
        // Only successful encoding seeds this single-value memo. Decoding arbitrary
        // equivalent JSON must never make those bytes a canonical Session receipt.
        private string _encodedFenceBase, _encodedFenceJson;
        private object[] _encodedFenceExtensions;
        private static object[] FenceExtensionValues(FlowV2SessionFence fence)
        {
            var cancel = fence.acceptanceCancel; var origin = fence.acceptanceOrigin;
            var abort = fence.storageAbort; var termination = fence.taskTermination;
            // Private scalar snapshots preserve nulls and do not retain mutable DTOs.
            return new object[] {
                cancel != null, cancel?.version, cancel?.intentId, cancel?.operationId, cancel?.suiteRunId,
                cancel?.commitId, cancel?.deadlineUtcMs, cancel?.requestedAtUtcMs,
                origin != null, origin?.version, origin?.suiteRunId, origin?.operationId, origin?.commitId,
                origin?.serviceLifecycleId, origin?.editorIdentity, origin?.deadlineUtcMs,
                abort != null, abort?.version, abort?.code, abort?.observedCommitId, abort?.observedSha256,
                abort?.requestedAtUtcMs, abort?.releaseDeadlineUtcMs, abort?.reportDeadlineUtcMs,
                abort?.observedRevision, abort?.terminatedAtUtcMs, abort?.observedByteCount,
                termination != null, termination?.version, termination?.observedByteCount,
                termination?.scope, termination?.code, termination?.detail, termination?.status,
                termination?.observedCommitId, termination?.observedSha256, termination?.writerIsolation,
                termination?.observedRevision, termination?.finishedAtUtcMs
            };
        }
        private static FlowV2SessionFence CopyDecodedFence(FlowV2SessionFence fence)
        {
            var copier = FlowServiceBinding.PersistenceServices;
            var copy = copier.Copy(fence, FlowDtoPolicy.Instance);
            // Generic persistence deliberately skips NonSerialized fields. Session codecs
            // append these four extensions, so copy their DTO graphs explicitly as well.
            copy.acceptanceCancel = copier.Copy(fence.acceptanceCancel, FlowDtoPolicy.Instance);
            copy.acceptanceOrigin = copier.Copy(fence.acceptanceOrigin, FlowDtoPolicy.Instance);
            copy.storageAbort = copier.Copy(fence.storageAbort, FlowDtoPolicy.Instance);
            copy.taskTermination = copier.Copy(fence.taskTermination, FlowDtoPolicy.Instance);
            return copy;
        }
        public string EncodeV2SessionFence(FlowV2SessionFence fence)
        {
            if (fence == null) throw new ArgumentNullException(nameof(fence));
            string baseJson = JsonUtility.ToJson(fence);
            var extensions = FenceExtensionValues(fence);
            if (_encodedFenceJson != null && string.Equals(_encodedFenceBase, baseJson, StringComparison.Ordinal)
                && _encodedFenceExtensions.SequenceEqual(extensions)) return _encodedFenceJson;
            string json = FlowServiceBinding.RequireService<IFlowAcceptanceSessionServices>().EncodeAcceptanceSession(baseJson, fence);
            DecodeV2SessionFence(json);
            _encodedFenceBase = baseJson; _encodedFenceExtensions = extensions; _encodedFenceJson = json;
            return json;
        }
        public FlowV2SessionFence DecodeV2SessionFence(string json)
        {
            if (json == null || json.Length > 65536) throw new FormatException("FLOW_V2_FENCE_INVALID");
            if (_decodedFence != null && string.Equals(json, _decodedFenceJson, StringComparison.Ordinal))
                return CopyDecodedFence(_decodedFence);
            FlowStepJsonCodec.ValidateArtifactJson(json);
            var root = FlowStepJsonCodec.ParseObject(json);
            var fields = V2FenceStrings.Concat(V2FenceIntegers).Concat(V2FenceBooleans).ToArray();
            var extensions = new[] { "acceptanceCancel", "acceptanceOrigin", "storageAbort", "taskTermination" };
            if (root.Elements().Count() != fields.Length + extensions.Count(name => root.Element(name) != null)
                || root.Elements().Any(field => !extensions.Contains(field.Name.LocalName, StringComparer.Ordinal) && !fields.Contains(field.Name.LocalName, StringComparer.Ordinal)))
                throw new FormatException("FLOW_V2_FENCE_FIELDS_INVALID");
            foreach (var name in V2FenceStrings) FlowStepJsonCodec.RequireType(root.Element(name), "string");
            foreach (var name in V2FenceBooleans) FlowStepJsonCodec.RequireType(root.Element(name), "boolean");
            foreach (var name in V2FenceIntegers)
            {
                var value = root.Element(name); FlowStepJsonCodec.RequireType(value, "number");
                if (!long.TryParse(value.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)
                    || number < 0 || ((name == "preparedByteCount" || name == "predecessorByteCount") && number > int.MaxValue))
                    throw new FormatException("FLOW_V2_FENCE_INTEGER_INVALID");
            }
            if (root.Element("storageFormatVersion").Value != "2" || (root.Element("phaseProtocolVersion").Value != "1" && root.Element("phaseProtocolVersion").Value != "3"))
                throw new FormatException("FLOW_V2_FENCE_VERSION_UNSUPPORTED");
            foreach (var name in new[] { "suiteRunId", "operationId", "serviceLifecycleId", "editorIdentity" })
                if (string.IsNullOrWhiteSpace(root.Element(name).Value)) throw new FormatException("FLOW_V2_FENCE_IDENTITY_INVALID");
            var decoded = FlowServiceBinding.RequireService<IFlowAcceptanceSessionServices>()
                .DecodeAcceptanceSession(json, JsonUtility.FromJson<FlowV2SessionFence>(json));
            _decodedFence = CopyDecodedFence(decoded);
            _decodedFenceJson = json;
            return decoded;
        }
    }
}
