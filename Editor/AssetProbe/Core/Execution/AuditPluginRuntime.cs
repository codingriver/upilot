using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using UnityEditor;
using UnityEditor.Compilation;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>插件唯一扫描所有者。只管理审计任务，不拥有 UPilot 服务生命周期。</summary>
    [InitializeOnLoad]
    public static class AuditPluginRuntime
    {
        private sealed class Run
        {
            internal AuditRequest Request;
            internal AuditScanner Scanner;
            internal IEnumerator<AuditResultItem> Iterator;
            internal AuditResultSet Result;
            internal readonly Stopwatch Clock = new Stopwatch();
            internal string State = "running";
            internal string Reason;
            internal string DesiredTerminal;
            internal string Cleanup = "pending";
            internal long Generation;
            internal bool Terminal;
            internal bool CompletedNotification;
            internal bool ResourceQuarantine;
            internal double CleanupDeadline;
        }
        private static readonly Dictionary<string, Run> Runs = new Dictionary<string, Run>();
        private static readonly Queue<string> History = new Queue<string>();
        private static readonly int MainThread = Thread.CurrentThread.ManagedThreadId;
        private static Run s_active;
        private static bool s_enabled;
        private static readonly AuditGuiResourceState GuiResources = new AuditGuiResourceState();
        public static Func<string> AdmissionFailure;
        public static event Action<AuditRunStatus> Completed;

        static AuditPluginRuntime()
        {
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += () => InterruptForDomainExit("domain_reload");
            EditorApplication.quitting += () => InterruptForDomainExit("editor_quit");
            EditorApplication.playModeStateChanged += _ => Interrupt("editor_mode_changed");
            CompilationPipeline.compilationStarted += _ => Interrupt("compilation_started");
        }

        public static void SetEnabled(bool enabled)
        {
            RequireMainThread();
            s_enabled = enabled;
            if (!enabled)
            {
                Interrupt("plugin_disabled");
                DependencyGuidIndexService.CancelAll();
            }
        }

        public static AuditPluginObservation Observe()
        {
            RequireMainThread();
            bool pending = DependencyGuidIndexService.HasPendingWork;
            var operation = SpriteReplaceService.Observe();
            var generic = AssetOperationService.Observe();
            return new AuditPluginObservation
            {
                enabled = s_enabled, uguiAvailable = AuditUiAccess.Provider != null,
                hasActiveWork = s_active != null || GuiResources.HasActiveWork || operation.hasActiveWork || generic.hasActiveWork,
                cleanupPending = pending || GuiResources.CleanupUnverified || operation.cleanupPending || generic.cleanupPending || (s_active != null && (s_active.State == "cancelling" || s_active.ResourceQuarantine)),
                holdsUnityResources = GuiResources.HasActiveWork || s_active?.Iterator != null || (s_active?.ResourceQuarantine ?? false) || operation.holdsUnityResources || generic.holdsUnityResources,
                scanId = s_active?.Request.scanId,
                status = s_active?.State ?? (generic.hasActiveWork ? generic.status : operation.hasActiveWork ? operation.status : GuiResources.CleanupUnverified ? "cleanup_unverified" : GuiResources.Editing ? "writing" : pending ? "draining" : "idle")
            };
        }

        public static AuditRunStatus Start(AuditRequest request)
        {
            RequireMainThread();
            RequireAvailable();
            if (request == null) throw new ArgumentNullException(nameof(request));
            // JsonUtility copies public value inputs only; neither request construction nor acceptance reads preferences.
            var frozen = JsonUtility.FromJson<AuditRequest>(JsonUtility.ToJson(request));
            Validate(frozen);
            AuditSceneScopes.Freeze(frozen);
            frozen.uguiAvailable = AuditUiAccess.Provider != null;
            frozen.scanId = string.IsNullOrEmpty(frozen.scanId) ? Guid.NewGuid().ToString("D") : frozen.scanId;
            if (Runs.ContainsKey(frozen.scanId)) throw new ArgumentException("scanId 已被使用；观察原扫描，不得重放。");
            AuditMode mode = (AuditMode)Enum.Parse(typeof(AuditMode), frozen.mode);
            var result = new AuditResultSet
            {
                Id = frozen.scanId, Mode = mode, PageId = PageFor(mode), Title = AuditNames.GetTitle(mode),
                ScopeDescription = frozen.scope + " | " + frozen.folder,
                ConfigTemplateName = frozen.rules.Name
            };
            AuditScanner scanner = CreateScanner(frozen, result);
            var run = new Run { Request = frozen, Result = result, Scanner = scanner,
                Generation = DependencyGuidIndexService.Generation };
            // Admission and ownership commit occur without a yield or external callback between them.
            s_active = run;
            Runs.Add(frozen.scanId, run);
            History.Enqueue(frozen.scanId);
            while (History.Count > 8) Runs.Remove(History.Dequeue());
            run.Clock.Start();
            if (!frozen.uguiAvailable && (mode == AuditMode.UITextLocalization || mode == AuditMode.MissingSprite && frozen.checkImage))
                AuditScanner.RecordCoverageGap(result, "ugui_provider_unavailable", "UGUI Provider 不可用，跳过 Image/Text 分支；其它可用分支继续，扫描覆盖不完整。");
            try { run.Iterator = scanner.Scan().GetEnumerator(); }
            catch (Exception exception) { Fail(run, exception); }
            return SnapshotStatus(run);
        }

        public static AuditRunStatus Status(string scanId)
        {
            RequireMainThread();
            return SnapshotStatus(Get(scanId));
        }

        public static AuditResultPage Results(string scanId, int offset = 0, int limit = 100)
        {
            RequireMainThread();
            if (offset < 0 || limit < 1 || limit > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
            return ReadResults(Get(scanId), offset, limit);
        }

        public static AuditResultPage Snapshot(string scanId)
        {
            RequireMainThread();
            Run run = Get(scanId);
            if (!run.Terminal) throw new InvalidOperationException("扫描尚未结束，不能生成终态快照。");
            return ReadResults(run, 0, run.Result.Items.Count);
        }

        public static AuditRunStatus Cancel(string scanId)
        {
            RequireMainThread();
            Run run = Get(scanId);
            if (!run.Terminal) End(run, "cancelled", "user_cancelled");
            return SnapshotStatus(run);
        }

        public static void OpenWindow()
        {
            RequireMainThread();
            if (!s_enabled) throw new InvalidOperationException("AssetProbe 插件未启用。");
            AssetProbeWindow.OpenPluginWindow();
        }

        public static void Interrupt(string reason)
        {
            RequireMainThread();
            SpriteReplaceService.Interrupt(reason);
            AssetOperationService.Interrupt(reason);
            InterruptAuditOnly(reason);
        }

        public static void InterruptAuditOnly(string reason)
        {
            RequireMainThread();
            if (s_active != null && !s_active.Terminal) End(s_active, "interrupted", reason);
        }

        // 域即将消失，不能等待下一个 update。保留未验证清理事实并通知宿主落盘，绝不当作已清理。
        internal static void InterruptForDomainExit(string reason)
        {
            Interrupt(reason);
            if (s_active != null && !s_active.Terminal) FinishIfDrained(s_active, true);
        }

        internal static AuditResultSet NativeResult(string scanId) => Get(scanId).Result;
        internal static bool BeginGuiWrite(out string error)
        {
            try { RequireAvailable(); GuiResources.Begin(); error = null; return true; }
            catch (Exception exception) { error = exception.Message; return false; }
        }
        internal static void EndGuiWrite() { GuiResources.End(); }
        internal static void ReleaseGuiPrefab(GameObject root, string assetPath)
        {
            GuiResources.Release(() => PrefabUtility.UnloadPrefabContents(root), assetPath);
        }

        private static void RequireAvailable(Action authorizedAdmission = null)
        {
            if (!s_enabled) throw new InvalidOperationException("AssetProbe 插件未启用。");
            if (s_active != null || GuiResources.HasActiveWork || DependencyGuidIndexService.HasPendingWork || SpriteReplaceService.Observe().hasActiveWork || AssetOperationService.Observe().hasActiveWork)
                throw new InvalidOperationException("AssetProbe 有扫描或资源清理尚未结束。");
            RequireStableEditMode();
            if (authorizedAdmission != null) { authorizedAdmission(); return; }
            string refusal = AdmissionFailure?.Invoke();
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
        }

        internal static void RequireOperationAvailable(Action authorizedAdmission = null)
        {
            RequireMainThread();
            RequireAvailable(authorizedAdmission);
        }

        internal static void RequireOperationContinuation(Action authorizedAdmission = null)
        {
            RequireMainThread();
            if (!s_enabled) throw new InvalidOperationException("AssetProbe 插件未启用。");
            RequireStableEditMode();
            if (authorizedAdmission != null) { authorizedAdmission(); return; }
            string refusal = AdmissionFailure?.Invoke();
            if (!string.IsNullOrEmpty(refusal)) throw new InvalidOperationException(refusal);
        }

        private static void RequireStableEditMode()
        {
            if (EditorApplication.isCompiling || EditorApplication.isUpdating || EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("审计只允许在稳定 EditMode 执行。");
        }

        private static void Tick()
        {
            Run run = s_active;
            if (run == null) return;
            if (run.Terminal)
            {
                if (!DependencyGuidIndexService.HasPendingWork && !run.ResourceQuarantine) s_active = null;
                return;
            }
            if (run.DesiredTerminal != null) { FinishIfDrained(run); return; }
            try
            {
                RequireStableEditMode();
                if (run.Clock.Elapsed.TotalSeconds >= run.Request.timeoutSeconds - 30)
                { End(run, "failed", "scan_deadline_exceeded"); return; }
                if (!AuditSceneScopes.IsCurrent(run.Request))
                { End(run, "interrupted", "source_changed"); return; }
                if (run.Generation != DependencyGuidIndexService.Generation)
                { End(run, "interrupted", "source_changed"); return; }
                var slice = Stopwatch.StartNew();
                for (int count = 0; count < 200 && slice.ElapsedMilliseconds < 8; count++)
                {
                    if (!run.Iterator.MoveNext()) { End(run, "completed", null); break; }
                    AuditResultItem item = run.Iterator.Current;
                    if (item == null) break;
                    if (AuditConfigStore.ShouldIncludeResult(run.Result.Mode, item, out string ruleName, run.Request.rules))
                        run.Result.Items.Add(item);
                    else
                    {
                        run.Result.IgnoredCount++;
                        if (run.Request.rules.ShowIgnoredResults)
                        { item.IsIgnored = true; item.MatchedRule = ruleName; run.Result.Items.Add(item); }
                    }
                }
            }
            catch (Exception exception) { Fail(run, exception); }
        }

        private static void Fail(Run run, Exception exception)
        {
            if (DependencyGuidIndexInvalidatedException.Contains(exception))
            {
                PackageDiagnostics.Log("AssetProbe", LogType.Warning, "[AssetProbe] source_changed：" + run.Request.scanId + " | " + exception);
                End(run, "interrupted", "source_changed");
                return;
            }
            PackageDiagnostics.Log("AssetProbe", LogType.Error, "[AssetProbe] 扫描失败：" + run.Request.scanId + " | ", exception);
            End(run, "failed", exception.GetType().Name + ": " + exception.Message);
        }

        private static void End(Run run, string terminal, string reason)
        {
            if (run.DesiredTerminal != null || run.Terminal) return;
            run.DesiredTerminal = terminal;
            run.CleanupDeadline = Math.Min(run.Request.timeoutSeconds - 15, run.Clock.Elapsed.TotalSeconds + 15);
            run.Reason = reason;
            run.State = "cancelling";
            run.Scanner.CancelRequested = true;
            try { run.Iterator?.Dispose(); }
            catch (Exception exception)
            {
                run.Cleanup = "unverified";
                run.ResourceQuarantine = true;
                run.DesiredTerminal = "failed";
                run.Reason = (reason ?? "") + " | cleanup: " + exception.Message;
                PackageDiagnostics.LogException("AssetProbe", exception);
            }
            finally { run.Iterator = null; run.Scanner.Dispose(); }
            FinishIfDrained(run);
        }

        private static void FinishIfDrained(Run run, bool domainExiting = false)
        {
            bool pending = DependencyGuidIndexService.HasPendingWork;
            if (pending && !domainExiting && run.Clock.Elapsed.TotalSeconds < run.CleanupDeadline) return;
            run.ResourceQuarantine |= run.Result.ScanReport.Failures.Any(failure => failure.FailureType == AuditScanFailureType.PrefabUnloadFailed);
            if (pending || run.ResourceQuarantine)
                run.Cleanup = "unverified";
            else if (run.Cleanup != "unverified") run.Cleanup = "verified";
            run.State = run.DesiredTerminal;
            if (run.State == "completed" && run.Cleanup != "verified") run.State = "failed";
            run.Terminal = true;
            run.Result.ElapsedSeconds = run.Clock.Elapsed.TotalSeconds;
            if (run.State == "completed") run.Result.ScanReport.CompletePendingCandidates();
            run.Result.RefreshStatistics();
            run.Clock.Stop();
            if (run.State == "completed")
            { AuditResultRepository.Set(run.Result); AuditSessionStore.Add(run.Result); }
            if (!pending && !run.ResourceQuarantine) s_active = null;
            if (!run.CompletedNotification)
            {
                run.CompletedNotification = true;
                try { Completed?.Invoke(SnapshotStatus(run)); }
                catch (Exception exception) { PackageDiagnostics.LogException("AssetProbe", exception); }
            }
        }

        private static string Coverage(Run run)
        {
            if (run.Reason == "source_changed") return "invalidated";
            if (!run.Terminal) return "pending";
            if (run.State != "completed" || !run.Result.ScanReport.IsComplete || run.Result.CoverageGaps.Count > 0) return "partial";
            return "complete_within_declared_scope";
        }

        private static AuditRunStatus SnapshotStatus(Run run)
        {
            var result = run.Result;
            return new AuditRunStatus
            {
                scanId = run.Request.scanId, mode = run.Request.mode, status = run.State,
                terminal = run.Terminal, reason = run.Reason, coverage = Coverage(run), cleanupState = run.Cleanup,
                progress = run.Scanner.Progress, progressText = run.Scanner.ProgressText,
                uguiAvailable = run.Request.uguiAvailable, coverageGaps = new List<string>(result.CoverageGaps),
                elapsedSeconds = run.Clock.Elapsed.TotalSeconds, timeoutSeconds = run.Request.timeoutSeconds,
                resultCount = result.Items.Count, ignoredCount = result.IgnoredCount,
                candidateCount = result.ScanReport.CandidateCount, successCount = result.ScanReport.SuccessCount,
                pendingCount = result.ScanReport.PendingCount, loadVerifiedCount = result.ScanReport.LoadVerifiedCount, failedCount = result.ScanReport.FailedCount, incompleteCount = result.ScanReport.IncompleteCount,
                skippedCount = result.ScanReport.SkippedCount, strategy = run.Request.strategy,
                indexVersion = result.DependencyIndexVersion, indexAssetCount = result.DependencyIndexAssetCount,
                indexReferenceCount = result.DependencyIndexReferenceCount,
                validationCount = result.ValidatedCandidateCount, fallbackCount = result.FallbackCount,
                rulesJson = JsonUtility.ToJson(run.Request.rules), requestJson = JsonUtility.ToJson(run.Request),
                projectPath = Path.GetDirectoryName(Application.dataPath), sourceGeneration = run.Generation,
                failures = result.ScanReport.Failures.Select(failure => new AuditFailureDto
                { assetPath = failure.AssetPath, objectPath = failure.ObjectPath, kind = failure.FailureType.ToString(),
                    reason = failure.Reason, detail = failure.Detail }).ToList()
            };
        }

        private static AuditResultPage ReadResults(Run run, int offset, int limit)
        {
            var page = new AuditResultPage { scanId = run.Request.scanId, status = run.State, coverage = Coverage(run),
                offset = offset, total = run.Result.Items.Count };
            foreach (AuditResultItem item in run.Result.Items.Skip(offset).Take(limit))
                page.items.Add(JsonUtility.FromJson<AuditFinding>(JsonUtility.ToJson(item)));
            page.hasMore = offset + page.items.Count < page.total;
            return page;
        }

        private static Run Get(string scanId)
        {
            if (string.IsNullOrEmpty(scanId) || !Runs.TryGetValue(scanId, out Run run))
                throw new ArgumentException("扫描不存在或已超过本次 Editor 会话保留范围。");
            return run;
        }

        private static void RequireMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != MainThread)
                throw new InvalidOperationException("AuditPluginRuntime 必须在 Unity 主线程调用。");
        }

        private static void Validate(AuditRequest request)
        {
            if (!Enum.TryParse(request.mode, out AuditMode mode) || !Enum.IsDefined(typeof(AuditMode), mode) ||
                mode == AuditMode.AuditConfiguration || mode == AuditMode.CurrentResultStatistics || mode == AuditMode.SessionStatistics)
                throw new ArgumentException("不支持的审计模式。");
            request.mode = mode.ToString();
            if (request.timeoutSeconds < 60 || request.timeoutSeconds > 7200) throw new ArgumentException("总预算必须为 60..7200 秒。");
            if (request.rules == null || request.indexSettings == null) throw new ArgumentException("规则与索引设置不能为 null。");
            if (request.rules.IgnoreRules == null || request.rules.WhitelistRules == null ||
                request.rules.IgnoreRules.Count > 256 || request.rules.WhitelistRules.Count > 256)
                throw new ArgumentException("规则列表无效。");
            foreach (var rule in request.rules.IgnoreRules.Concat(request.rules.WhitelistRules))
            {
                if (rule == null || !Enum.IsDefined(typeof(AuditRuleTarget), rule.Target) ||
                    !Enum.IsDefined(typeof(AuditRuleMatchType), rule.MatchType) || (rule.Pattern?.Length ?? 0) > 4096)
                    throw new ArgumentException("审计规则无效。");
                if (rule.MatchType == AuditRuleMatchType.Regex && rule.Enabled)
                    new System.Text.RegularExpressions.Regex(rule.Pattern ?? "", System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }
            if (!Enum.TryParse(request.strategy, out DependencyScanStrategy strategy) || !Enum.IsDefined(typeof(DependencyScanStrategy), strategy))
                throw new ArgumentException("依赖策略无效。");
            request.strategy = strategy.ToString();
            if (request.maxDepth < 0 || request.maxDepth > 10000 || request.maxLength < 0 || request.highFanIn < 1 || request.highFanOut < 1)
                throw new ArgumentException("扫描数值参数超出范围。");
            if (request.indexSettings.MaxWorkerCount < 1 || request.indexSettings.MaxWorkerCount > 32)
                throw new ArgumentException("索引线程数必须为 1..32。");
            string[] objectScopes = { "CurrentScene", "LoadedScenes", "SelectedRoot", "PrefabFolder", "SelectedPrefab" };
            if (mode == AuditMode.DependencyManifest)
            {
                request.strategy = DependencyScanStrategy.UnityAssetDatabase.ToString();
                if (request.scope != "AssetSet" || request.rootAssets == null || request.rootAssets.Length == 0 ||
                    request.rootAssets.Any(x => !Guid.TryParseExact(x, "N", out _) && !IsAssetPath(x)))
                    throw new ArgumentException("需要明确的资产路径或 GUID");
            }
            else if (mode == AuditMode.CleanupCandidates)
            {
                if (request.scope != "AssetFolder" || !IsAssetPath(request.folder) ||
                    !(request.folder == "Assets" || request.folder.StartsWith("Assets/", StringComparison.Ordinal)) ||
                    !AssetDatabase.IsValidFolder(request.folder)) throw new ArgumentException("清理候选需要有效的 Assets 目录。");
                request.strategy = DependencyScanStrategy.UnityAssetDatabase.ToString();
            }
            else if (!objectScopes.Contains(request.scope)) throw new ArgumentException("扫描范围无效。");
            bool dependency = (int)mode <= 6;
            bool prefabOnly = mode == AuditMode.PrefabNested || mode == AuditMode.PrefabVariant || mode == AuditMode.PrefabOverride || mode == AuditMode.PrefabReference;
            bool sceneOnly = mode == AuditMode.SceneObjectReference || mode == AuditMode.SceneObjectStatistics;
            if (prefabOnly && request.scope != "PrefabFolder" && request.scope != "SelectedPrefab") throw new ArgumentException("此审计仅支持 Prefab 范围。");
            if (sceneOnly && (request.scope == "PrefabFolder" || request.scope == "SelectedPrefab")) throw new ArgumentException("此审计仅支持场景范围。");
            if (mode == AuditMode.PrefabDependencyHealth && request.scope != "PrefabFolder") throw new ArgumentException("依赖图需要 Prefab 目录。");
            if (mode == AuditMode.PrefabColliderStatistics && request.scope == "LoadedScenes") throw new ArgumentException("Collider 不支持全部已加载场景范围。");
            if ((dependency || request.scope == "PrefabFolder") &&
                (!AuditScanUtility.TryNormalizeAssetFolder(request.folder, out string folder) || !AssetDatabase.IsValidFolder(folder)))
                throw new ArgumentException("扫描目录无效，拒绝扩大范围。");
            if (request.scope == "SelectedRoot")
            {
                var root = AuditRequestIdentity.Resolve(request.rootGlobalObjectId);
                GameObject go = root is GameObject value ? value : (root as Component)?.gameObject;
                if (go == null || EditorUtility.IsPersistent(go) || !go.scene.IsValid() || !go.scene.isLoaded)
                    throw new ArgumentException("根节点必须是已加载场景中的对象。");
            }
            if (!string.IsNullOrEmpty(request.targetAssetPath) && !IsAssetPath(request.targetAssetPath))
                throw new ArgumentException("目标路径不在项目资产范围。");
            if (!IsAssetPath(request.folder)) throw new ArgumentException("扫描目录必须是规范化的项目资产路径。");
            var target = AuditScanner.ResolveTarget(request);
            if (dependency && (target == null || AssetDatabase.IsValidFolder(AssetDatabase.GetAssetPath(target))))
                throw new ArgumentException("依赖审计需要有效目标资源。");
            if (mode == AuditMode.SpriteExactReference && !(target is Sprite)) throw new ArgumentException("Sprite 精确引用必须指定 Sprite 子资源 localFileId。");
            if (request.scope == "SelectedPrefab" && (!(target is GameObject) || !AssetDatabase.GetAssetPath(target).EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("目标不是有效 Prefab。");
            if (mode == AuditMode.SceneObjectReference && (!(target is GameObject) && !(target is Component) || EditorUtility.IsPersistent(target)))
                throw new ArgumentException("场景引用需要场景对象。");
            if (mode == AuditMode.ComponentUsage && string.IsNullOrEmpty(request.componentType)) throw new ArgumentException("必须指定组件类型。");
        }

        private static bool IsAssetPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Contains("\\") || path.Contains(":")) return false;
            string[] parts = path.Split('/');
            return (parts[0] == "Assets" || parts[0] == "Packages") && parts.All(part => part != "" && part != "." && part != "..");
        }

        private static AuditPageId PageFor(AuditMode mode)
        {
            switch (mode)
            {
                case AuditMode.DirectReverseDependency: case AuditMode.RecursiveReverseDependency:
                case AuditMode.ReverseDependencyHierarchy: case AuditMode.SpriteExactReference: return AuditPageId.ReverseDependency;
                case AuditMode.DirectDependency: case AuditMode.RecursiveDependency: case AuditMode.DependencyManifest: case AuditMode.CleanupCandidates: case AuditMode.DependencyHierarchy: return AuditPageId.Dependency;
                case AuditMode.PrefabNested: case AuditMode.PrefabVariant: case AuditMode.PrefabOverride:
                case AuditMode.PrefabReference: case AuditMode.PrefabColliderStatistics: return AuditPageId.Prefab;
                case AuditMode.SceneObjectReference: case AuditMode.ComponentUsage: case AuditMode.SceneObjectStatistics: return AuditPageId.Scene;
                case AuditMode.MissingScript: case AuditMode.MissingSprite: case AuditMode.MissingReference: return AuditPageId.Missing;
                case AuditMode.PrefabDependencyHealth: return AuditPageId.Graph;
                case AuditMode.HierarchyConvention: return AuditPageId.Convention;
                case AuditMode.UITextLocalization: return AuditPageId.Text;
                default: throw new ArgumentException("不支持的扫描模式。");
            }
        }

        private static AuditScanner CreateScanner(AuditRequest request, AuditResultSet result)
        {
            switch (result.Mode)
            {
                case AuditMode.DirectDependency: case AuditMode.RecursiveDependency: case AuditMode.DependencyHierarchy:
                    return new DependencyAuditScanner(request, result);
                case AuditMode.DirectReverseDependency: case AuditMode.RecursiveReverseDependency: case AuditMode.ReverseDependencyHierarchy: case AuditMode.SpriteExactReference:
                    return new ReverseDependencyAuditScanner(request, result);
                case AuditMode.PrefabNested: case AuditMode.PrefabVariant: case AuditMode.PrefabOverride:
                    return new PrefabAuditScanner(request, result);
                case AuditMode.PrefabReference: return new PrefabReferenceAuditScanner(request, result);
                case AuditMode.DependencyManifest: return new DependencyManifestScanner(request, result);
                case AuditMode.CleanupCandidates: return new CleanupCandidatesScanner(request, result);
                case AuditMode.PrefabDependencyHealth: return new PrefabDependencyHealthScanner(request, result);
                case AuditMode.SceneObjectReference: case AuditMode.ComponentUsage: case AuditMode.SceneObjectStatistics:
                    return new SceneAuditScanner(request, result);
                case AuditMode.MissingReference: case AuditMode.MissingScript: case AuditMode.MissingSprite:
                    return new MissingAuditScanner(request, result);
                case AuditMode.HierarchyConvention: return new HierarchyConventionAuditScanner(request, result);
                case AuditMode.UITextLocalization: return new UITextAuditScanner(request, result);
                case AuditMode.PrefabColliderStatistics: return new PrefabColliderStatisticsScanner(request, result);
                default: throw new ArgumentException("不支持的扫描模式。");
            }
        }
    }
}
