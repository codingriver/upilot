// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;
using Debug = UnityEngine.Debug;

namespace CodingRiver.UPilot.UGUILayout
{
    [InitializeOnLoad]
    public static partial class UGUILayoutRuntime
    {
        internal sealed class Plan
        {
            internal LayoutRequest Request;
            internal LayoutPlanView View;
            internal string Fingerprint;
            internal RectTransform[] Targets;
            internal RectTransform[] WriteTargets;
            internal Func<Task<LayoutResult>> Execute;
            internal Func<Task> Validate;
            internal bool Consumed;
            internal long Revision;
            internal Action OwnerGuard;
            internal PackageOperationFailures Failures;
            internal long RetainedBytes;
        }
        [Serializable] private sealed class Receipt { public string id, fingerprint; public LayoutResult result; }
        [Serializable] private sealed class Receipts { public List<Receipt> items = new List<Receipt>(); }
        private static readonly Dictionary<string, Plan> Plans = new Dictionary<string, Plan>();
        private static readonly Dictionary<string, Receipt> Results = new Dictionary<string, Receipt>();
        private static readonly int MainThread = Thread.CurrentThread.ManagedThreadId;
        private const string ReceiptKey = "UPilot.UGUILayout.Receipts.v1";
        private static bool enabled, busy;
        private static long revision;
        private static CancellationTokenSource activeCancellation;
        public static Func<string> AdmissionFailure;
        public static Func<bool> RuntimeObservationAllowed;
        public static Func<string> DefaultCaptureDirectory;
        public static Func<Action> CaptureOwnerGuard;
        public static Func<string, string, Action> FlowOwnerGuard;
        public static Func<string, string, Action> FlowResourceReleaseGuard;
        private static Action authorizedOwner;
        private static Action authorizedRelease;
        private static PackageOperationFailures authorizedFailures;
        public static IDisposable AuthorizeOwnedWork(string runId, string occurrenceId) => AuthorizeOwnedWork(runId, occurrenceId, null);
        public static IDisposable AuthorizeOwnedWork(string runId, string occurrenceId, PackageOperationFailures failures)
        {
            RequireMain(); var owner = FlowOwnerGuard?.Invoke(runId, occurrenceId);
            if (owner == null || authorizedOwner != null) throw new InvalidOperationException("UGUI_OWNER_SCOPE_INVALID");
            var release = FlowResourceReleaseGuard?.Invoke(runId, occurrenceId);
            owner(); authorizedOwner = owner; authorizedRelease = release; authorizedFailures = failures; return new OwnerScope(owner);
        }
        private sealed class OwnerScope : IDisposable
        {
            private readonly Action owner;
            internal OwnerScope(Action value) { owner = value; }
            public void Dispose() { RequireMain(); if (ReferenceEquals(authorizedOwner, owner)) { authorizedOwner = null; authorizedRelease = null; authorizedFailures = null; } }
        }
        public static bool Enabled => enabled;
        public static bool Busy => busy || CaptureBusy;
        public static string ActiveId { get; private set; } = "";
        public static string CurrentOperationId => busy ? ActiveId : activeCapture?.Result.requestId ?? "";
        public static readonly string[] Operations = { "align", "distribute", "resize", "move", "siblings", "active", "group", "ungroup", "create", "component", "image", "copyNames", "batchAnalysis", "reorder", "document.create", "document.open", "document.reload", "document.save", "document.saveAs", "document.close", "document.arrange", "reference.add", "reference.update", "reference.remove", "reference.import", "runtime.apply" };
        static UGUILayoutRuntime()
        {
            Undo.undoRedoPerformed += InvalidatePlans;
            EditorApplication.playModeStateChanged += ModeChanged;
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            EditorApplication.quitting += Shutdown;
            RestoreCaptureReceipt();
            RestoreDocuments();
            try
            {
                var json = SessionState.GetString(ReceiptKey, "");
                if (!string.IsNullOrEmpty(json)) foreach (var receipt in JsonUtility.FromJson<Receipts>(json).items)
                {
                    if (receipt.result.status == "running") receipt.result = new LayoutResult { requestId = receipt.id, planId = receipt.result.planId, status = "interrupted", edited = "unknown", saved = "unknown", cleanup = "unverified", message = "Domain changed; execution was not replayed." };
                    Results[receipt.id] = receipt;
                }
            }
            catch (Exception ex) { PackageDiagnostics.LogException("UGUILayout", ex); }
        }
        public static void SetEnabled(bool value)
        {
            RequireMain(); enabled = value;
            if (!value) { InvalidatePlans(); activeCancellation?.Cancel(); CancelOwnedCapture(); CloseReferenceResources(); }
        }
        public static void Shutdown()
        {
            RequireMain(); PersistDocuments(); enabled = false; InvalidatePlans(); activeCancellation?.Cancel(); CancelOwnedCapture(); CloseReferenceResources();
        }
        public static void InvalidatePlans() { revision++; Plans.Clear(); }
        public static LayoutCatalog Catalog()
        {
            var reason = !enabled ? "PluginDisabled" : Busy ? "PluginBusy" : AdmissionFailure?.Invoke() ?? "";
            var result = new LayoutCatalog { enabled = enabled, busy = Busy, callableNow = string.IsNullOrEmpty(reason), reason = reason, operations = Operations.ToArray() };
            result.widgets = result.widgets.Concat(new[] { "prefab" }).Concat(UGUILayoutAdapters.WidgetNames).ToArray(); return result;
        }
        public static void RequireMain() { if (Thread.CurrentThread.ManagedThreadId != MainThread) throw new InvalidOperationException("UGUI_MAIN_THREAD_REQUIRED"); }
        internal static void Admit(bool runtime = false)
        {
            RequireMain();
            if (!enabled) throw new InvalidOperationException("UGUI_PLUGIN_DISABLED");
            if (Busy) throw new InvalidOperationException("UGUI_BUSY");
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode != EditorApplication.isPlaying)
                throw new InvalidOperationException("UGUI_EDITOR_UNSTABLE");
            if (!runtime && EditorApplication.isPlaying) throw new InvalidOperationException("UGUI_EDIT_MODE_REQUIRED");
            authorizedOwner?.Invoke();
            string reason = authorizedOwner != null ? "" : runtime ? (RuntimeObservationAllowed?.Invoke() == false ? "RuntimeObservationUnavailable" : "") : AdmissionFailure?.Invoke();
            if (!string.IsNullOrEmpty(reason)) throw new InvalidOperationException("UGUI_ADMISSION: " + reason);
        }
        public static LayoutInspection Inspect(string[] ids)
        {
            RequireMain(); if (ids == null || ids.Length > 200) throw new ArgumentException("UGUI_TARGET_LIMIT");
            return new LayoutInspection { objects = ids.Select(UGUILayoutIdentity.Rect).Select(UGUILayoutIdentity.Inspect).ToArray() };
        }
        public static async Task<LayoutPlanView> PreviewAsync(LayoutRequest request)
        {
            Admit();
            if (request == null || request.schemaVersion != 1 || !Operations.Contains(request.operation)) throw new ArgumentException("UGUI_REQUEST_INVALID");
            foreach (var id in Plans.Where(x => x.Value.View.expiresAtEditorSeconds < EditorApplication.timeSinceStartup).Select(x => x.Key).ToArray()) Plans.Remove(id);
            if (Plans.Count >= 128) throw new InvalidOperationException("UGUI_PLAN_CAPACITY");
            ValidateParameters(request.parameters ?? new LayoutParameters());
            request = Clone(request); request.parameters = request.parameters ?? new LayoutParameters();
            ValidateParameters(request.parameters);
            var plan = new Plan { Request = request, Revision = revision, OwnerGuard = authorizedOwner ?? CaptureOwnerGuard?.Invoke(), View = new LayoutPlanView {
                planId = Guid.NewGuid().ToString("D"), token = Guid.NewGuid().ToString("N"), operation = request.operation,
                expiresAtEditorSeconds = EditorApplication.timeSinceStartup + 300 } };
            var failures = authorizedFailures;
            busy = true; ActiveId = string.IsNullOrEmpty(request.requestId) ? plan.View.planId : request.requestId;
            try
            {
                var clock = Stopwatch.StartNew();
                if (request.operation.StartsWith("document.", StringComparison.Ordinal)) await PrepareDocument(plan);
                else if (request.operation.StartsWith("reference.", StringComparison.Ordinal)) await PrepareReference(plan);
                else if (request.operation == "runtime.apply") PrepareRuntimePatch(plan);
                else PrepareEdit(plan);
                plan.OwnerGuard?.Invoke();
                if (plan.RetainedBytes + Plans.Values.Sum(x => x.RetainedBytes) + ReferenceTextures.Values.Sum(x => x.Bytes) > TextureBudget) throw new InvalidOperationException("UGUI_PREVIEW_MEMORY_BUDGET");
                if (clock.Elapsed.TotalSeconds > 30 || plan.Revision != revision || !enabled) throw new InvalidOperationException("UGUI_PREVIEW_EXPIRED");
                plan.Targets = plan.Targets ?? Array.Empty<RectTransform>();
                plan.Fingerprint = Fingerprint(plan.Targets);
                Plans.Add(plan.View.planId, plan);
                return Clone(plan.View);
            }
            catch (Exception ex) { if (!(ex is OperationCanceledException)) PackageDiagnostics.OperationFailure("UGUILayout", ex, failures); throw; }
            finally { busy = false; ActiveId = ""; }
        }
        public static async Task<LayoutResult> ApplyAsync(LayoutApplyRequest request, string family = "")
        {
            RequireMain();
            if (request == null || !Guid.TryParse(request.requestId, out _)) throw new ArgumentException("UGUI_REQUEST_ID_REQUIRED");
            string fingerprint = Hash(JsonUtility.ToJson(request));
            if (Results.TryGetValue(request.requestId, out var previous))
            {
                if (previous.fingerprint != fingerprint) throw new InvalidOperationException("UGUI_REQUEST_ID_CONFLICT");
                return Clone(previous.result);
            }
            Admit();
            if (!Plans.TryGetValue(request.planId ?? "", out var plan) || plan.View.token != request.token || plan.Consumed || plan.Revision != revision || plan.View.expiresAtEditorSeconds < EditorApplication.timeSinceStartup)
                throw new InvalidOperationException("UGUI_PLAN_STALE");
            if (family == "document" && !plan.Request.operation.StartsWith("document.", StringComparison.Ordinal) || family == "reference" && !plan.Request.operation.StartsWith("reference.", StringComparison.Ordinal) || family == "layout" && (plan.Request.operation.StartsWith("document.", StringComparison.Ordinal) || plan.Request.operation.StartsWith("reference.", StringComparison.Ordinal))) throw new ArgumentException("UGUI_OPERATION_FAMILY_MISMATCH");
            if (Results.Count >= 256) throw new InvalidOperationException("UGUI_RECEIPT_CAPACITY");
            busy = true; ActiveId = request.requestId; activeCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var executionClock = Stopwatch.StartNew();
            var ownerGuard = authorizedOwner ?? CaptureOwnerGuard?.Invoke();
            plan.OwnerGuard = ownerGuard;
            var failures = plan.Failures = authorizedFailures;
            var receipt = new Receipt { id = request.requestId, fingerprint = fingerprint, result = new LayoutResult { requestId = request.requestId, planId = request.planId, status = "running" } };
            try
            {
                if (plan.Validate != null) await plan.Validate();
                activeCancellation.Token.ThrowIfCancellationRequested();
                ownerGuard?.Invoke();
                if (!enabled || plan.Revision != revision || plan.Fingerprint != Fingerprint(plan.Targets)) throw new InvalidOperationException("UGUI_PLAN_STALE");
                plan.Consumed = true; Results.Add(request.requestId, receipt); PersistReceipts();
                receipt.result.edited = "unknown";
                if (plan.Request.operation.StartsWith("document.", StringComparison.Ordinal) || plan.Request.operation.StartsWith("reference.", StringComparison.Ordinal)) receipt.result.saved = "unknown";
                PersistReceipts(); var result = await plan.Execute();
                result.requestId = request.requestId; result.planId = request.planId;
                if (executionClock.Elapsed.TotalSeconds >= 30)
                {
                    result.status = "timed_out"; result.message = "The original 30-second apply budget expired. Observed edit/save facts are retained; this request must not be replayed. " + result.message;
                    ReportTerminalError(failures, "UGUI apply deadline expired: " + request.requestId);
                }
                else if (activeCancellation.IsCancellationRequested) { result.status = "cancelled"; result.message = "Cancellation observed after execution; verified effect facts are retained. " + result.message; }
                receipt.result = result; PersistReceipts(); return Clone(result);
            }
            catch (Exception ex)
            {
                if (!(ex is OperationCanceledException)) PackageDiagnostics.OperationFailure("UGUILayout", ex, failures);
                receipt.result.status = ex is OperationCanceledException ? executionClock.Elapsed.TotalSeconds >= 30 ? "timed_out" : "cancelled" : "failed";
                if (ex is OperationCanceledException && receipt.result.status == "timed_out")
                    ReportTerminalError(failures, "UGUI apply deadline expired: " + request.requestId);
                receipt.result.message = ex.Message;
                if (Results.ContainsKey(request.requestId))
                {
                    try { PersistReceipts(); }
                    catch (Exception receiptError) when (failures != null) { failures.Additional(receiptError, "UGUI apply failure receipt"); }
                }
                throw;
            }
            finally { plan.Failures = null; if (plan.Consumed) Plans.Remove(request.planId); busy = false; ActiveId = ""; activeCancellation.Dispose(); activeCancellation = null; }
        }

        private static void ReportTerminalError(PackageOperationFailures failures, string message)
        {
            if (failures == null) PackageDiagnostics.Log("UGUILayout", LogType.Error, message);
            else failures.RecordTerminalError(message);
        }
        public static LayoutResult Status(string requestId)
        {
            RequireMain(); return Results.TryGetValue(requestId ?? "", out var receipt) ? Clone(receipt.result) : new LayoutResult { requestId = requestId, status = "unknown" };
        }
        internal static CancellationToken ActiveToken => activeCancellation?.Token ?? CancellationToken.None;
        internal static void ValidateParameters(LayoutParameters p)
        {
            if (p == null) throw new ArgumentException("UGUI_PARAMETERS_REQUIRED");
            if (new[] { p.gap, p.width, p.height, p.x, p.y, p.opacity, p.rotation, p.spacing, p.color.r, p.color.g, p.color.b, p.color.a }.Any(value => !UGUILayoutGeometry.Finite(value))) throw new ArgumentException("UGUI_PARAMETER_NONFINITE");
        }
        private static void PersistReceipts() => SessionState.SetString(ReceiptKey, JsonUtility.ToJson(new Receipts { items = Results.Values.ToList() }));
        internal static T Clone<T>(T value) => JsonUtility.FromJson<T>(JsonUtility.ToJson(value));
        internal static string Hash(string text)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
        }
        internal static string Fingerprint(RectTransform[] targets)
        {
            var b = new StringBuilder();
            var objects = new HashSet<GameObject>();
            foreach (var target in targets)
            {
                if (!target) throw new InvalidOperationException("UGUI_TARGET_DELETED");
                for (Transform p = target; p; p = p.parent) objects.Add(p.gameObject);
                foreach (Transform child in target) objects.Add(child.gameObject);
            }
            if (objects.Count > 4000) throw new InvalidOperationException("UGUI_SNAPSHOT_LIMIT");
            var stage = PrefabStageUtility.GetCurrentPrefabStage(); b.Append(stage != null ? stage.assetPath : "scene");
            if (stage != null && stage.prefabContentsRoot)
                foreach (var transform in stage.prefabContentsRoot.GetComponentsInChildren<Transform>(true)) objects.Add(transform.gameObject);
            if (objects.Count > 4000) throw new InvalidOperationException("UGUI_SNAPSHOT_LIMIT");
            if (stage != null) b.Append(stage.GetType().GetProperty("autoSave", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(stage));
            foreach (var go in objects.OrderBy(UGUILayoutIdentity.Id, StringComparer.Ordinal))
            {
                b.Append(UGUILayoutIdentity.Id(go)).Append('|').Append(go.scene.handle).Append('|').Append(go.scene.path).Append('|').Append(go.name).Append('|').Append(go.hideFlags).Append('|').Append(go.activeSelf).Append('|').Append(go.transform.GetSiblingIndex());
                foreach (var component in go.GetComponents<Component>())
                {
                    if (!component) { b.Append("missing"); continue; }
                    b.Append(component.GetType().AssemblyQualifiedName).Append(EditorJsonUtility.ToJson(component));
                }
                foreach (Transform child in go.transform) b.Append(UGUILayoutIdentity.Id(child));
                string prefab = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
                if (!string.IsNullOrEmpty(prefab)) b.Append(AssetDatabase.GetAssetDependencyHash(prefab));
            }
            return Hash(b.ToString());
        }
        internal static void RequireWritable(RectTransform target, bool geometry, string persistencePolicy = "editOnly")
        {
            if (persistencePolicy != "editOnly" && persistencePolicy != "respectStage") throw new ArgumentException("UGUI_PERSISTENCE_POLICY_INVALID");
            if (EditorUtility.IsPersistent(target) || !target.gameObject.scene.IsValid() || (target.hideFlags & HideFlags.NotEditable) != 0)
                throw new InvalidOperationException("UGUI_TARGET_READ_ONLY");
            var stage = PrefabStageUtility.GetPrefabStage(target.gameObject);
            if (stage != null)
            {
                var property = stage.GetType().GetProperty("autoSave", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                if (property == null || !(property.GetValue(stage) is bool autoSave)) throw new InvalidOperationException("UGUI_PREFAB_AUTOSAVE_UNKNOWN");
                if (autoSave && persistencePolicy == "editOnly")
                    throw new InvalidOperationException("UGUI_PREFAB_AUTOSAVE: Disable Auto Save for this explicit-save editing session.");
                if (!AssetDatabase.IsOpenForEdit(stage.assetPath)) throw new InvalidOperationException("UGUI_ASSET_READ_ONLY");
            }
            if (geometry && (target.drivenByObject || target.GetComponent<ContentSizeFitter>()?.enabled == true || target.GetComponent<AspectRatioFitter>()?.enabled == true || target.parent?.GetComponent<LayoutGroup>()?.enabled == true))
                throw new InvalidOperationException("UGUI_LAYOUT_DRIVEN: " + target.name);
            if (geometry && (AnimationMode.InAnimationMode() || target.GetComponentsInParent<Animator>(true).Any(x => x.enabled)))
                throw new InvalidOperationException("UGUI_ANIMATION_DRIVEN: " + target.name);
        }
        internal static void MarkEdited(IEnumerable<RectTransform> targets)
        {
            foreach (var target in targets.Where(x => x))
            {
                foreach (var component in target.GetComponents<Component>().Where(x => x))
                    if (PrefabUtility.IsPartOfPrefabInstance(component)) PrefabUtility.RecordPrefabInstancePropertyModifications(component);
                EditorSceneManager.MarkSceneDirty(target.gameObject.scene);
            }
        }
    }
}
