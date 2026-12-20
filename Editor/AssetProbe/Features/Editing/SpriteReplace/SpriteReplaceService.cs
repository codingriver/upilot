using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>One domain-local owner for Sprite preview/apply. No journal, replay or failure recovery.</summary>
    [InitializeOnLoad]
    public static class SpriteReplaceService
    {
        private sealed class Plan
        {
            internal string Id = Guid.NewGuid().ToString("N");
            internal string Token = Guid.NewGuid().ToString("N");
            internal SpriteReplaceRequest Request;
            internal string[] Paths;
            internal Dictionary<string, string> Baseline;
            internal List<SpriteReplaceResultItem> Rows;
            internal double Expires;
        }

        private sealed class Run
        {
            internal AssetOperationStatus Status;
            internal CodingRiver.UPilot.PackageOperationFailures Failures;
            internal readonly List<SpriteReplaceResultItem> Rows = new List<SpriteReplaceResultItem>();
            internal readonly Stopwatch Clock = Stopwatch.StartNew();
            internal IEnumerator Iterator;
            internal Task Pending;
            internal GameObject Root;
            internal bool CancelRequested;
            internal string CancelReason;
            internal bool CleanupFailed;
            internal Exception CleanupError;
            internal AssetOperationAuthorization Authorization;
            internal string PreviewParentScope, PreviewPaths, PreviewSource, PreviewTarget;
            internal bool PreviewSelectedAll;
        }

        private static readonly Dictionary<string, Run> Runs = new Dictionary<string, Run>(StringComparer.Ordinal);
        private static readonly Dictionary<string, Plan> Plans = new Dictionary<string, Plan>(StringComparer.Ordinal);
        private static readonly Queue<string> History = new Queue<string>();
        private static readonly int MainThread = Thread.CurrentThread.ManagedThreadId;
        private static Run active;

        public static Action<string, Exception> FailureLogger;
        // Integration rejects documents owned by other editors without coupling the standalone assembly.
        public static Func<string, string> DocumentAdmissionFailure;
        internal static Func<Task> BeforeHashAsync;
        internal static Action<string> BeforeSave;
        internal static Action<string> BeforeVerification;
        internal static Func<GameObject, string, bool> SavePrefabOverride;

        static SpriteReplaceService() { EditorApplication.update += Tick; }

        public static AssetOperationCatalog Catalog()
        {
            RequireMainThread();
            return new AssetOperationCatalog
            {
                enabled = AuditPluginRuntime.Observe().enabled,
                uguiAvailable = AuditUiAccess.Provider != null,
                operations = new List<AssetOperationDescriptor>
                {
                    new AssetOperationDescriptor { id = "sprite_replace", label = "Sprite 引用替换", kind = "write",
                        available = true, previewRequired = true, targets = "Assets Prefab / folders",
                        effects = "SpriteRenderer.sprite / optional UGUI Image.sprite",
                        limitation = "No Scene, Tilemap, custom fields or automatic retry. First failure stops subsequent writes." }
                }
            };
        }

        public static AssetOperationStatus Preview(SpriteReplaceRequest request, AssetOperationAuthorization authorization = null)
        {
            RequireMainThread();
            if (request == null) throw new ArgumentNullException(nameof(request));
            RejectDuplicate(request.requestId);
            AuditPluginRuntime.RequireOperationAvailable(authorization?.admissionGuard);
            authorization?.businessGuard?.Invoke();
            var frozen = Copy(request);
            // JsonUtility serializes null arrays as empty arrays. Preserve the API's null=all selection contract.
            frozen.selectedItemIds = request.selectedItemIds == null ? null : request.selectedItemIds.ToArray();
            frozen.requestId = NormalizeRequestId(frozen.requestId);
            Validate(frozen);
            Run run = Start(frozen.requestId, "sprite_replace_preview", 120, authorization);
            run.PreviewParentScope = authorization?.parentScope;
            run.PreviewPaths = string.Join("\n", frozen.paths.OrderBy(path => path, StringComparer.Ordinal));
            run.PreviewSource = frozen.source.guid + ":" + frozen.source.localFileId;
            run.PreviewTarget = frozen.target.guid + ":" + frozen.target.localFileId;
            run.PreviewSelectedAll = frozen.selectedItemIds == null;
            if (frozen.source.guid == frozen.target.guid && frozen.source.localFileId == frozen.target.localFileId)
            {
                run.Status.coverage = "complete_within_declared_scope";
                Finish(run, "no_op", null);
                return Snapshot(run);
            }
            run.Iterator = PreviewSteps(run, frozen);
            return Snapshot(run);
        }

        public static AssetOperationStatus Apply(SpriteReplaceApplyRequest request, AssetOperationAuthorization authorization = null)
        {
            RequireMainThread();
            if (request == null) throw new ArgumentNullException(nameof(request));
            RejectDuplicate(request.requestId);
            AuditPluginRuntime.RequireOperationAvailable(authorization?.admissionGuard);
            authorization?.businessGuard?.Invoke();
            if (string.IsNullOrEmpty(request.planId) || !Plans.TryGetValue(request.planId, out Plan plan) ||
                request.token != plan.Token || string.IsNullOrEmpty(request.token))
                throw new InvalidOperationException("plan_invalid: 计划不存在、已消费或 token 不匹配；请重新预览。");
            if (EditorApplication.timeSinceStartup >= plan.Expires)
            {
                Plans.Remove(plan.Id);
                throw new InvalidOperationException("plan_expired: 请重新预览。");
            }
            var run = Start(NormalizeRequestId(request.requestId), "sprite_replace_apply", 600, authorization);
            // Consume before the first possible yield. Neither failure nor cancellation restores it.
            Plans.Remove(plan.Id);
            run.Status.planId = plan.Id;
            run.Rows.AddRange(plan.Rows.Select(Copy));
            run.Status.candidateCount = plan.Paths.Length;
            run.Status.coverage = "complete_within_declared_scope";
            run.Iterator = ApplySteps(run, plan);
            return Snapshot(run);
        }

        public static AssetOperationStatus Status(string taskIdOrRequestId) { RequireMainThread(); return Snapshot(Get(taskIdOrRequestId)); }

        public static AssetOperationStatus RequireNoOpPreview(string taskIdOrRequestId, string parentScope,
            string[] paths = null, SpriteAssetReference source = null, SpriteAssetReference target = null)
        {
            RequireMainThread();
            Run run = Get(taskIdOrRequestId);
            if (!run.Status.terminal || run.Status.kind != "sprite_replace_preview" || run.Status.status != "no_op" ||
                string.IsNullOrEmpty(parentScope) || parentScope != run.PreviewParentScope || !run.PreviewSelectedAll ||
                !string.IsNullOrEmpty(run.Status.planId) || !string.IsNullOrEmpty(run.Status.token))
                throw new InvalidOperationException("no_op_preview_binding_mismatch");
            if (paths != null && string.Join("\n", paths.OrderBy(path => path, StringComparer.Ordinal)) != run.PreviewPaths ||
                source != null && ReferenceBinding(source) != run.PreviewSource || target != null && ReferenceBinding(target) != run.PreviewTarget)
                throw new InvalidOperationException("no_op_preview_input_mismatch");
            return Snapshot(run);
        }

        private static string ReferenceBinding(SpriteAssetReference value)
        {
            if (string.IsNullOrEmpty(value.guid) || !long.TryParse(value.localFileId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long id))
                throw new ArgumentException("Sprite identity invalid.");
            return value.guid.ToLowerInvariant() + ":" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public static bool TryStatus(string taskIdOrRequestId, out AssetOperationStatus status)
        {
            RequireMainThread();
            var run = Runs.Values.FirstOrDefault(value => value.Status.operationTaskId == taskIdOrRequestId || value.Status.requestId == taskIdOrRequestId);
            status = run == null ? null : Snapshot(run);
            return run != null;
        }

        public static SpriteReplaceResultPage Results(string taskIdOrRequestId, int offset = 0, int limit = 100)
        {
            RequireMainThread();
            if (offset < 0 || limit < 1 || limit > 500) throw new ArgumentOutOfRangeException(nameof(limit));
            Run run = Get(taskIdOrRequestId);
            return new SpriteReplaceResultPage { operationTaskId = run.Status.operationTaskId, requestId = run.Status.requestId,
                status = run.Status.status, coverage = run.Status.coverage, offset = offset, total = run.Rows.Count,
                hasMore = offset + limit < run.Rows.Count, items = run.Rows.Skip(offset).Take(limit).Select(Copy).ToList() };
        }

        public static AssetOperationStatus Cancel(string taskIdOrRequestId)
        {
            RequireMainThread();
            Run run = Get(taskIdOrRequestId);
            if (!run.Status.terminal) { run.CancelRequested = true; run.CancelReason = "user_cancelled"; run.Status.status = "cancelling"; }
            return Snapshot(run);
        }

        public static AssetOperationObservation Observe()
        {
            RequireMainThread();
            return new AssetOperationObservation { hasActiveWork = active != null,
                cleanupPending = active != null && (active.CleanupFailed || active.CancelRequested || active.Status.terminal),
                holdsUnityResources = active?.Root != null || (active?.CleanupFailed ?? false),
                operationTaskId = active?.Status.operationTaskId, status = active?.Status.status ?? "idle" };
        }

        public static void Interrupt(string reason)
        {
            RequireMainThread();
            Plans.Clear();
            if (active == null || active.Status.terminal) return;
            active.CancelRequested = true;
            active.CancelReason = reason;
            active.Status.status = "cancelling";
            // Dispose immediately on reload/quit; no business callback is resumed in a new domain.
            if (reason == "domain_reload" || reason == "editor_quit") Finish(active, "interrupted", reason);
        }

        public static void Interrupt(string taskIdOrRequestId, string reason)
        {
            RequireMainThread();
            Run run = Runs.Values.FirstOrDefault(value => value.Status.operationTaskId == taskIdOrRequestId || value.Status.requestId == taskIdOrRequestId);
            if (run == null) return;
            if (!string.IsNullOrEmpty(run.Status.planId)) Plans.Remove(run.Status.planId);
            if (run.Status.terminal) return;
            run.CancelRequested = true;
            run.CancelReason = reason;
            run.Status.status = "cancelling";
        }

        private static Run Start(string requestId, string kind, double budget, AssetOperationAuthorization authorization)
        {
            if (authorization != null) budget = Math.Min(budget, authorization.remainingSeconds?.Invoke() ?? budget);
            if (budget <= 0) throw new TimeoutException("parent_deadline_exceeded");
            var run = new Run { Status = new AssetOperationStatus { operationTaskId = Guid.NewGuid().ToString("N"),
                requestId = requestId, kind = kind, status = "running", coverage = "pending", timeoutSeconds = budget }, Authorization = authorization, Failures = authorization?.failures };
            active = run;
            Runs.Add(run.Status.operationTaskId, run);
            History.Enqueue(run.Status.operationTaskId);
            while (History.Count > 8)
            {
                string old = History.Dequeue();
                if (Runs.TryGetValue(old, out Run previous) && !string.IsNullOrEmpty(previous.Status.planId)) Plans.Remove(previous.Status.planId);
                Runs.Remove(old);
            }
            return run;
        }

        private static void Tick()
        {
            Run run = active;
            if (run == null) return;
            if (run.Status.terminal)
            {
                if (run.Pending != null && run.Pending.IsCompleted)
                {
                    if (run.Pending.IsFaulted) Log(run, "pending_read_failed", run.Pending.Exception);
                    run.Pending = null;
                }
                if (!run.CleanupFailed && run.Pending == null && run.Root == null) active = null;
                return;
            }
            var slice = Stopwatch.StartNew();
            try
            {
                if (run.Clock.Elapsed.TotalSeconds >= run.Status.timeoutSeconds)
                    throw new TimeoutException("operation_deadline_exceeded");
                run.Authorization?.businessGuard?.Invoke();
                if (run.Pending != null && !run.Pending.IsCompleted) return;
                if (run.CancelRequested) { Finish(run, run.CancelReason == "user_cancelled" ? "cancelled" : "interrupted", run.CancelReason); return; }
                AuditPluginRuntime.RequireOperationContinuation(run.Authorization?.admissionGuard);
                int steps = 0;
                do
                {
                    run.Authorization?.businessGuard?.Invoke();
                    bool more = run.Iterator.MoveNext();
                    if (run.CleanupFailed) { Finish(run, "failed", "cleanup_unverified: " + run.CleanupError?.Message); break; }
                    if (!more) { Finish(run, "completed", null); break; }
                    if (run.Pending != null || run.CancelRequested) break;
                } while (++steps < 200 && slice.Elapsed.TotalMilliseconds < 4);
            }
            catch (Exception exception)
            {
                Log(run, "operation_failed", exception);
                Finish(run, "failed", exception.GetType().Name + ": " + exception.Message);
            }
            finally { run.Status.maxSliceMilliseconds = Math.Max(run.Status.maxSliceMilliseconds, slice.Elapsed.TotalMilliseconds); }
        }

        private static IEnumerator PreviewSteps(Run run, SpriteReplaceRequest request)
        {
            string[] paths = ExpandPaths(request);
            run.Status.candidateCount = paths.Length;
            var dependencies = new HashSet<string>(paths, StringComparer.Ordinal);
            foreach (string path in paths)
            {
                foreach (string dependency in AssetDatabase.GetDependencies(path, true)) dependencies.Add(dependency);
                yield return null;
            }
            dependencies.Add(AssetDatabase.GetAssetPath(SpriteReplaceIdentity.Resolve(request.source)));
            dependencies.Add(AssetDatabase.GetAssetPath(SpriteReplaceIdentity.Resolve(request.target)));
            string[] files = dependencies.Where(path => (path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal)) &&
                !AssetDatabase.IsValidFolder(path)).OrderBy(path => path, StringComparer.Ordinal).ToArray();
            if (files.Length > 20000) throw new InvalidOperationException("scope_incomplete: 依赖超过 20000 项，请缩小范围。");
            Task<Dictionary<string, string>> initial = HashFiles(run, files);
            yield return null;
            var baseline = Complete(run, initial);
            var scope = new HashSet<string>(paths, StringComparer.Ordinal);
            var selected = request.selectedItemIds == null ? null : new HashSet<string>(request.selectedItemIds, StringComparer.Ordinal);
            foreach (string path in paths)
            {
                run.Status.currentPath = path;
                SpriteReplaceIdentity.RequireClean(path);
                run.Root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    var keys = new HashSet<string>(StringComparer.Ordinal);
                    foreach (Component component in run.Root.GetComponentsInChildren<Component>(request.includeInactive))
                    {
                        yield return null;
                        if (component == null) throw new InvalidOperationException("scope_incomplete: Missing Script " + path);
                        if (!(request.includeSpriteRenderer && component is SpriteRenderer) && !(request.includeImage && AuditUiAccess.IsImage(component))) continue;
                        var property = new SerializedObject(component).FindProperty(SpriteReplaceIdentity.Field);
                        if (property == null || property.propertyType != SerializedPropertyType.ObjectReference) throw new InvalidOperationException("unsupported_field: " + path);
                        if (!SpriteReplaceIdentity.Matches(property.objectReferenceValue, request.source)) continue;
                        string key = SpriteReplaceIdentity.Key(component, path);
                        if (!keys.Add(key)) throw new InvalidOperationException("identity_ambiguous: 重复组件身份 " + path);
                        Component owner = SpriteReplaceIdentity.Owner(component, path, out bool existingOverride);
                        string ownerPath = AssetDatabase.GetAssetPath(owner);
                        string ownerId = SpriteReplaceIdentity.ItemId(ownerPath, SpriteReplaceIdentity.Key(owner, ownerPath));
                        string id = SpriteReplaceIdentity.ItemId(path, key);
                        bool direct = path == ownerPath && id == ownerId;
                        bool inScope = scope.Contains(ownerPath);
                        run.Rows.Add(new SpriteReplaceResultItem { itemId = id, assetPath = path,
                            objectPath = SpriteReplaceIdentity.DisplayPath(component.transform), componentType = component.GetType().FullName,
                            componentId = key, sourceAssetPath = ownerPath, sourceItemId = ownerId,
                            existingOverride = direct && existingOverride, kind = direct ? "direct" : inScope ? "inherited" : "blocked",
                            selected = direct && (selected == null || selected.Contains(id)),
                            status = direct ? "planned" : inScope ? "inherited_impact" : "blocked",
                            reason = !inScope ? "blocked_by_scope" : SpriteAssignmentFields.WillInitialize(owner, SpriteReplaceIdentity.Field, SpriteReplaceIdentity.Resolve(request.target)) ? SpriteAssignmentFields.InitializationEffect : null });
                        if (run.Rows.Count > 20000) throw new InvalidOperationException("scope_incomplete: 引用超过 20000 项，请缩小范围。");
                    }
                }
                finally { ReleaseRoot(run, path); }
                run.Status.inspectedCount++;
                yield return null;
            }
            if (selected != null && selected.Except(run.Rows.Where(row => row.kind == "direct").Select(row => row.itemId)).Any())
                throw new InvalidOperationException("selection_invalid: 选择项不属于当前直接写入集合。");
            var directById = run.Rows.Where(row => row.kind == "direct").ToDictionary(row => row.itemId, StringComparer.Ordinal);
            foreach (var row in run.Rows.Where(row => row.kind == "inherited"))
            {
                if (!directById.TryGetValue(row.sourceItemId, out var source))
                { row.kind = "blocked"; row.status = "blocked"; row.reason = "source_field_not_covered"; }
                else { row.selected = source.selected; row.status = source.selected ? "inherited_impact" : "excluded"; }
            }
            // Scope exclusions are explicit only through a new selection preview.
            foreach (var row in run.Rows.Where(row => row.kind == "blocked")) row.selected = selected == null;
            Task<Dictionary<string, string>> final = HashFiles(run, files);
            yield return null;
            RequireSame(baseline, Complete(run, final));
            run.Status.coverage = "complete_within_declared_scope";
            if (run.Rows.Any(row => row.kind == "blocked" && row.selected)) yield break;
            if (!run.Rows.Any(row => row.kind == "direct" && row.selected)) { run.Status.status = "no_op"; yield break; }
            string[] order = Order(paths);
            var plan = new Plan { Request = request, Paths = order, Baseline = baseline,
                Rows = run.Rows.Select(Copy).ToList(), Expires = EditorApplication.timeSinceStartup + 300 };
            Plans.Add(plan.Id, plan);
            run.Status.planId = plan.Id;
            run.Status.token = plan.Token;
        }

        private static IEnumerator ApplySteps(Run run, Plan plan)
        {
            var selected = run.Rows.Where(row => row.kind == "direct" && row.selected).ToArray();
            var writePaths = new HashSet<string>(selected.Select(row => row.assetPath), StringComparer.Ordinal);
            Task<Dictionary<string, string>> preflight = HashFiles(run, plan.Baseline.Keys.ToArray(), true, writePaths);
            yield return null;
            RequireSame(plan.Baseline, Complete(run, preflight));
            foreach (string path in plan.Paths) SpriteReplaceIdentity.RequireClean(path);
            foreach (string path in writePaths)
                if (!AssetDatabase.IsOpenForEdit(path, StatusQueryOptions.UseCachedIfPossible)) throw new InvalidOperationException("asset_read_only: " + path);
            SpriteReplaceIdentity.Resolve(plan.Request.source);
            Sprite target = SpriteReplaceIdentity.Resolve(plan.Request.target);
            foreach (string path in plan.Paths)
            {
                var edits = selected.Where(row => row.assetPath == path).ToArray();
                if (edits.Length == 0) continue;
                run.Status.currentPath = path;
                Task<Dictionary<string, string>> check = HashFiles(run, plan.Baseline.Keys.ToArray(), true);
                yield return null;
                RequireSame(plan.Baseline, Complete(run, check));
                SpriteReplaceIdentity.RequireClean(path);
                run.Root = PrefabUtility.LoadPrefabContents(path);
                Dictionary<string, string> before;
                try
                {
                    var components = run.Root.GetComponentsInChildren<Component>(true).Where(component => component != null)
                        .ToDictionary(component => SpriteReplaceIdentity.Key(component, path), StringComparer.Ordinal);
                    var editedKeys = new HashSet<string>(edits.Select(row => row.componentId), StringComparer.Ordinal);
                    before = SpriteReplaceIdentity.Snapshot(run.Root, path, editedKeys);
                    foreach (var row in edits.Where(row => row.reason == SpriteAssignmentFields.InitializationEffect)) SpriteAssignmentFields.IncludeInitialization(before, row.componentId);
                    foreach (var row in edits)
                    {
                        if (!components.TryGetValue(row.componentId, out Component component) || component.GetType().FullName != row.componentType)
                            throw new InvalidOperationException("identity_ambiguous: " + row.itemId);
                        var serialized = new SerializedObject(component);
                        var property = serialized.FindProperty(SpriteReplaceIdentity.Field);
                        if (property == null || !SpriteReplaceIdentity.Matches(property.objectReferenceValue, plan.Request.source))
                            throw new InvalidOperationException("baseline_changed: " + row.itemId);
                        var owner = SpriteReplaceIdentity.Owner(component, path, out bool isOverride);
                        if (AssetDatabase.GetAssetPath(owner) != path || isOverride != row.existingOverride)
                            throw new InvalidOperationException("baseline_changed: ownership " + row.itemId);
                        GameObject instance = row.existingOverride ? PrefabUtility.GetNearestPrefabInstanceRoot(component) : null;
                        PropertyModification[] modifications = instance != null ? PrefabUtility.GetPropertyModifications(instance) : null;
                        Object source = PrefabUtility.GetCorrespondingObjectFromSource(component);
                        bool retained = false;
                        if (row.existingOverride)
                        {
                            foreach (var modification in modifications ?? Array.Empty<PropertyModification>())
                                if (modification.target == source && modification.propertyPath == SpriteReplaceIdentity.Field)
                                { modification.objectReference = target; retained = true; }
                            if (!retained) throw new InvalidOperationException("override_preservation_unsupported: " + row.itemId);
                        }
                        bool initializes = row.reason == SpriteAssignmentFields.InitializationEffect;
                        if (SpriteAssignmentFields.WillInitialize(component, SpriteReplaceIdentity.Field, target) != initializes) throw new InvalidOperationException("baseline_changed: SpriteRenderer initialization state");
                        var spriteFields = SpriteAssignmentFields.Capture(component, SpriteReplaceIdentity.Field, initializes);
                        property.objectReferenceValue = target;
                        serialized.ApplyModifiedPropertiesWithoutUndo();
                        if (modifications != null) PrefabUtility.SetPropertyModifications(instance, modifications);
                        spriteFields?.CompleteAssignment();
                        row.status = "modified_in_memory";
                        yield return null;
                    }
                    // Component processing yields. Revalidate the frozen disk baseline and document ownership immediately before save.
                    Task<Dictionary<string, string>> beforeSave = HashFiles(run, plan.Baseline.Keys.ToArray(), true, writePaths);
                    yield return null;
                    RequireSame(plan.Baseline, Complete(run, beforeSave));
                    SpriteReplaceIdentity.RequireClean(path);
                    if (!AssetDatabase.IsOpenForEdit(path, StatusQueryOptions.UseCachedIfPossible)) throw new InvalidOperationException("asset_read_only: " + path);
                    run.Authorization?.businessGuard?.Invoke();
                    AuditPluginRuntime.RequireOperationContinuation(run.Authorization?.admissionGuard);
                    BeforeSave?.Invoke(path);
                    // A thrown/false save has unknown effects. Never read back after that failure.
                    run.Status.fileMayHaveChanged = true;
                    bool success;
                    if (SavePrefabOverride != null) success = SavePrefabOverride(run.Root, path);
                    else PrefabUtility.SaveAsPrefabAsset(run.Root, path, out success);
                    if (!success) throw new IOException("save_failed: " + path);
                    run.Status.savedCount++;
                    foreach (var row in edits) row.status = "saved";
                }
                finally { ReleaseRoot(run, path); }
                yield return null;
                BeforeVerification?.Invoke(path);
                run.Root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    var components = run.Root.GetComponentsInChildren<Component>(true).Where(component => component != null)
                        .ToDictionary(component => SpriteReplaceIdentity.Key(component, path), StringComparer.Ordinal);
                    foreach (var row in edits)
                    {
                        if (!components.TryGetValue(row.componentId, out var component)) throw new InvalidOperationException("verification_failed: missing component " + row.itemId);
                        var property = new SerializedObject(component).FindProperty(SpriteReplaceIdentity.Field);
                        if (property == null || !SpriteReplaceIdentity.Matches(property.objectReferenceValue, plan.Request.target))
                            throw new InvalidOperationException("verification_failed: sprite " + row.itemId);
                        SpriteReplaceIdentity.Owner(component, path, out bool isOverride);
                        if (isOverride != row.existingOverride) throw new InvalidOperationException("verification_failed: override " + row.itemId);
                    }
                    var after = SpriteReplaceIdentity.Snapshot(run.Root, path, new HashSet<string>(edits.Select(row => row.componentId), StringComparer.Ordinal));
                    if (before.Count != after.Count || before.Any(pair => !after.TryGetValue(pair.Key, out string value) || value != pair.Value))
                    {
                        var changed = before.FirstOrDefault(pair => !after.TryGetValue(pair.Key, out string value) || value != pair.Value);
                        string oldLine = changed.Value?.Split('\n').FirstOrDefault(line => !after.TryGetValue(changed.Key, out string value) || !value.Split('\n').Contains(line));
                        throw new InvalidOperationException("verification_failed: 非目标字段或结构发生变化 " + path + " object=" + changed.Key + " field=" + oldLine);
                    }
                    foreach (var row in edits) row.status = "verified";
                    run.Status.verifiedCount++;
                }
                finally { ReleaseRoot(run, path); }
                // Update only this verified owned file, never accept a changed unrelated baseline.
                Task<Dictionary<string, string>> saved = HashFiles(run, new[] { path });
                yield return null;
                foreach (var pair in Complete(run, saved)) plan.Baseline[pair.Key] = pair.Value;
                run.Status.inspectedCount++;
            }
            // Inheritance propagation is verified from its actual persisted consumer, not inferred from a saved source.
            foreach (var group in run.Rows.Where(row => row.kind == "inherited" && row.selected).GroupBy(row => row.assetPath))
            {
                string path = group.Key;
                run.Status.currentPath = path;
                SpriteReplaceIdentity.RequireClean(path);
                run.Root = PrefabUtility.LoadPrefabContents(path);
                try
                {
                    var components = run.Root.GetComponentsInChildren<Component>(true).Where(component => component != null)
                        .ToDictionary(component => SpriteReplaceIdentity.Key(component, path), StringComparer.Ordinal);
                    foreach (var row in group)
                    {
                        if (!components.TryGetValue(row.componentId, out var component) ||
                            !SpriteReplaceIdentity.Matches(new SerializedObject(component).FindProperty(SpriteReplaceIdentity.Field)?.objectReferenceValue, plan.Request.target))
                            throw new InvalidOperationException("verification_failed: inherited sprite " + row.itemId);
                        var owner = SpriteReplaceIdentity.Owner(component, path, out _);
                        string ownerPath = AssetDatabase.GetAssetPath(owner);
                        if (SpriteReplaceIdentity.ItemId(ownerPath, SpriteReplaceIdentity.Key(owner, ownerPath)) != row.sourceItemId)
                            throw new InvalidOperationException("verification_failed: inherited ownership " + row.itemId);
                        row.status = "source_verified";
                        yield return null;
                    }
                }
                finally { ReleaseRoot(run, path); }
            }
            Task<Dictionary<string, string>> final = HashFiles(run, plan.Baseline.Keys.ToArray(), true);
            yield return null;
            RequireSame(plan.Baseline, Complete(run, final));
            run.Status.fileMayHaveChanged = false;
        }

        private static Task<Dictionary<string, string>> HashFiles(Run run, string[] paths, bool exactFiles = false, HashSet<string> writable = null)
        {
            string project = Path.GetDirectoryName(Application.dataPath);
            string[] files = exactFiles ? paths : paths.SelectMany(path => new[] { path, path + ".meta" }).Distinct(StringComparer.Ordinal).ToArray();
            var physical = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string file in files)
            {
                string fullPath = Path.GetFullPath(Path.Combine(project, file));
                if (file.StartsWith("Packages/", StringComparison.Ordinal))
                {
                    var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(file);
                    if (package != null) fullPath = Path.Combine(package.resolvedPath, file.Substring(("Packages/" + package.name + "/").Length));
                }
                physical.Add(file, fullPath);
            }
            var hook = BeforeHashAsync;
            var task = Task.Run(async () =>
            {
                if (hook != null) await hook().ConfigureAwait(false);
                var result = new Dictionary<string, string>(StringComparer.Ordinal);
                using (var hash = SHA256.Create())
                    foreach (string file in files)
                    {
                        string fullPath = physical[file];
                        if (!File.Exists(fullPath)) throw new IOException("baseline_unreadable: " + file);
                        if (writable != null && writable.Contains(file) && (File.GetAttributes(fullPath) & FileAttributes.ReadOnly) != 0)
                            throw new IOException("asset_read_only: " + file);
                        using (var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                            result.Add(file, BitConverter.ToString(hash.ComputeHash(stream)));
                    }
                return result;
            });
            run.Pending = task;
            return task;
        }

        private static Dictionary<string, string> Complete(Run run, Task<Dictionary<string, string>> task)
        {
            if (!task.IsCompleted) throw new InvalidOperationException("Read worker must complete before consumption.");
            run.Pending = null;
            return task.GetAwaiter().GetResult();
        }

        private static void RequireSame(Dictionary<string, string> expected, Dictionary<string, string> actual)
        {
            foreach (var pair in expected)
                if (!actual.TryGetValue(pair.Key, out string hash) || hash != pair.Value)
                    throw new InvalidOperationException("baseline_changed: " + pair.Key);
        }

        private static string[] ExpandPaths(SpriteReplaceRequest request)
        {
            var paths = new HashSet<string>(StringComparer.Ordinal);
            foreach (string path in request.paths)
            {
                if (AssetDatabase.IsValidFolder(path))
                    foreach (string guid in AssetDatabase.FindAssets("t:Prefab", new[] { path }))
                    {
                        string candidate = AssetDatabase.GUIDToAssetPath(guid);
                        if (candidate.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) &&
                            (request.recursive || Path.GetDirectoryName(candidate)?.Replace('\\', '/') == path)) paths.Add(candidate);
                    }
                else
                {
                    if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) || AssetDatabase.LoadAssetAtPath<GameObject>(path) == null)
                        throw new ArgumentException("unsupported_prefab: " + path);
                    paths.Add(path);
                }
            }
            if (paths.Count > 20000) throw new InvalidOperationException("scope_incomplete: Prefab 超过 20000 项。");
            return paths.OrderBy(path => path, StringComparer.Ordinal).ToArray();
        }

        internal static string[] Order(string[] paths)
        {
            var scope = new HashSet<string>(paths, StringComparer.Ordinal);
            var degree = new Dictionary<string, int>(StringComparer.Ordinal);
            var dependents = paths.ToDictionary(path => path, _ => new List<string>(), StringComparer.Ordinal);
            var result = new List<string>();
            foreach (string path in paths)
            {
                var dependencies = AssetDatabase.GetDependencies(path, false).Where(value => value != path && scope.Contains(value)).Distinct().ToArray();
                degree.Add(path, dependencies.Length);
                foreach (string dependency in dependencies) dependents[dependency].Add(path);
            }
            var ready = new SortedSet<string>(degree.Where(pair => pair.Value == 0).Select(pair => pair.Key), StringComparer.Ordinal);
            while (ready.Count > 0)
            {
                string path = ready.Min;
                ready.Remove(path);
                result.Add(path);
                foreach (string dependent in dependents[path]) if (--degree[dependent] == 0) ready.Add(dependent);
            }
            if (result.Count != paths.Length) throw new InvalidOperationException("dependency_cycle: " + string.Join(",", degree.Where(pair => pair.Value > 0).Take(8).Select(pair => pair.Key)));
            return result.ToArray();
        }

        private static void Validate(SpriteReplaceRequest request)
        {
            if (request.paths == null || request.paths.Length == 0 || request.paths.Length > 20000) throw new ArgumentException("paths 必须包含 Assets 下的 Prefab 或目录。");
            foreach (string path in request.paths)
                if (string.IsNullOrEmpty(path) || !(path == "Assets" || path.StartsWith("Assets/", StringComparison.Ordinal)) ||
                    path.Contains('\\') || path.Contains(':') || path.Split('/').Any(part => part.Length == 0 || part == "." || part == ".."))
                    throw new ArgumentException("scope_invalid: " + path);
            if (!request.includeSpriteRenderer && !request.includeImage) throw new ArgumentException("至少选择一个 Sprite 字段适配器。");
            if (request.includeImage && AuditUiAccess.Provider == null) throw new InvalidOperationException("ugui_provider_unavailable: 请显式仅选择 SpriteRenderer。");
            var source = SpriteReplaceIdentity.Resolve(request.source);
            var target = SpriteReplaceIdentity.Resolve(request.target);
            // Normalize strings once so matching never depends on leading zeros/case.
            NormalizeReference(request.source, source);
            NormalizeReference(request.target, target);
            if (request.selectedItemIds != null && (request.selectedItemIds.Length > 20000 || request.selectedItemIds.Any(string.IsNullOrEmpty)))
                throw new ArgumentException("selectedItemIds 无效。");
        }

        private static void NormalizeReference(SpriteAssetReference reference, Sprite sprite)
        {
            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long id);
            reference.guid = guid;
            reference.localFileId = id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        private static void ReleaseRoot(Run run, string path)
        {
            if (run.Root == null) return;
            try { run.Authorization?.releaseGuard?.Invoke(); PrefabUtility.UnloadPrefabContents(run.Root); run.Root = null; SpriteReplaceIdentity.ClearLoadedIdentity(); }
            catch (Exception exception)
            {
                run.CleanupFailed = true;
                run.CleanupError = exception;
                Log(run, "prefab_release_failed: " + path, exception);
            }
        }

        private static void Finish(Run run, string state, string error)
        {
            if (run.Status.terminal) return;
            if (state == "completed" && run.Status.status == "no_op") state = "no_op";
            try { (run.Iterator as IDisposable)?.Dispose(); }
            catch (Exception exception) { run.CleanupFailed = true; Log(run, "cleanup_failed", exception); state = "failed"; error = (error ?? "") + " | cleanup: " + exception.Message; }
            finally { run.Iterator = null; run.Authorization = null; }
            if (run.CleanupFailed) { state = "failed"; error = (error ?? "") + " | cleanup_unverified: " + run.CleanupError?.Message; }
            run.Status.status = state;
            run.Status.error = error;
            run.Status.terminal = true;
            if (state != "completed" && state != "no_op")
            {
                run.Status.coverage = run.Status.kind == "sprite_replace_preview" ? "incomplete" : run.Status.coverage;
                foreach (var row in run.Rows.Where(row => row.selected && row.status != "verified" && row.status != "source_verified"))
                { row.status = "not_completed"; row.reason = error; }
            }
            run.Clock.Stop();
            if (!run.CleanupFailed && run.Root == null && (run.Pending == null || run.Pending.IsCompleted))
            {
                if (run.Pending?.IsFaulted ?? false) Log(run, "pending_read_failed", run.Pending.Exception);
                run.Pending = null;
                active = null;
            }
        }

        private static void Log(Run run, string context, Exception exception)
        {
            string message = "[AssetProbe Sprite] " + context + " task=" + run.Status.operationTaskId + " request=" + run.Status.requestId + " path=" + run.Status.currentPath +
                " saved=" + run.Status.savedCount + " verified=" + run.Status.verifiedCount + " unfinishedItems=" + run.Rows.Count(row => row.selected && row.status != "verified" && row.status != "source_verified");
            if (run.Failures != null)
            {
                if (context == "operation_failed") run.Failures.Record(exception, message);
                else if (context == "cleanup_failed" || context.StartsWith("prefab_release_failed", StringComparison.Ordinal))
                    run.Failures.RecordCleanup(exception, message);
                else run.Failures.Additional(exception, message);
                return;
            }
            if (FailureLogger != null)
            {
                try { FailureLogger(message, exception); return; }
                catch (Exception loggingFailure) { PackageDiagnostics.LogException("AssetProbe", loggingFailure); }
            }
            PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException(message, exception));
        }

        private static AssetOperationStatus Snapshot(Run run)
        {
            var status = Copy(run.Status);
            status.elapsedSeconds = run.Clock.Elapsed.TotalSeconds;
            status.resultCount = run.Rows.Count;
            status.directCount = run.Rows.Count(row => row.kind == "direct");
            status.inheritedCount = run.Rows.Count(row => row.kind == "inherited");
            status.blockedCount = run.Rows.Count(row => row.kind == "blocked" && row.selected);
            status.excludedBlockedCount = run.Rows.Count(row => row.kind == "blocked" && !row.selected);
            status.selectedCount = run.Rows.Count(row => row.kind == "direct" && row.selected);
            status.cleanupPending = run.CleanupFailed || run.Pending != null && run.Status.terminal;
            return status;
        }

        private static Run Get(string id)
        {
            if (!string.IsNullOrEmpty(id))
            {
                if (Runs.TryGetValue(id, out var run)) return run;
                run = Runs.Values.FirstOrDefault(value => value.Status.requestId == id);
                if (run != null) return run;
            }
            throw new ArgumentException("operation_not_found: 仅保留当前 Editor domain 最近 8 个任务。");
        }

        private static void RejectDuplicate(string id)
        {
            if (!string.IsNullOrEmpty(id) && (Runs.Values.Any(run => run.Status.requestId == id || run.Status.operationTaskId == id) || AssetOperationService.TryStatus(id, out _)))
                throw new InvalidOperationException("request_already_used: 请查询原任务；不得重放。");
        }

        private static string NormalizeRequestId(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return Guid.NewGuid().ToString("N");
            if (id.Length > 128) throw new ArgumentException("requestId 超过 128 字符。");
            return id;
        }

        private static T Copy<T>(T value) => JsonUtility.FromJson<T>(JsonUtility.ToJson(value));
        private static void RequireMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThread) throw new InvalidOperationException("SpriteReplaceService 必须在 Unity 主线程调用。");
        }
    }
}
