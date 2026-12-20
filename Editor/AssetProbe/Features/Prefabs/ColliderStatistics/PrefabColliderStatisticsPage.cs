using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using static Codingriver.AssetProbe.Editor.ColliderAssetTargets;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>
    /// 统计 Prefab 中的 Collider、Is Trigger、Rigidbody 和组件状态，并提供受控的 Is Trigger On → Off 操作。
    /// </summary>
    public sealed class PrefabColliderStatisticsPage : AuditPageBase, IAuditTargetPage
    {
        private const string PrefsKeyPrefix = "AssetProbe.PrefabColliderStatistics.v1.";
        private const string ScanFolderGuidKey = "ScanFolderGuid";
        private const string ScanFolderPathKey = "ScanFolderPath";
        private const string TargetGuidKey = "TargetGuid";
        private const string TargetPathKey = "TargetPath";
        private const string ScopeKey = "Scope";
        private const string IncludeInactiveKey = "IncludeInactive";
        private const string HierarchyRootPreferenceField = "HierarchyRoot";

        private UnityEngine.Object m_target;
        private Transform m_hierarchyRoot;
        private string m_folder;
        private AuditColliderScope m_scope = AuditColliderScope.PrefabFolder;
        private bool m_includeInactive = true;
        private bool IsEditingBusy => AuditPluginRuntime.Observe().hasActiveWork;
        private readonly ColliderResultViewDefinition m_resultViewDefinition;

        private int m_sourceCount;
        private int m_sourceWithColliderCount;
        private int m_colliderCount;
        private int m_triggerOnCount;
        private int m_triggerOffCount;
        private int m_enabledColliderCount;
        private int m_disabledColliderCount;
        private int m_inactiveHierarchyCount;
        private int m_rigidbodyCount;
        private int m_boxColliderCount;
        private int m_sphereColliderCount;
        private int m_capsuleColliderCount;
        private int m_meshColliderCount;
        private int m_otherColliderCount;

        private sealed class ColliderBatchTarget
        {
            public readonly AuditResultItem Primary;
            public readonly List<AuditResultItem> EvidenceItems = new List<AuditResultItem>();

            public ColliderBatchTarget(AuditResultItem item)
            {
                Primary = item;
                EvidenceItems.Add(item);
            }
        }

        private sealed class ColliderBatchPlan
        {
            public int PrefabCount;
            public int TriggerOnCount;
            public readonly List<ColliderBatchTarget> Targets = new List<ColliderBatchTarget>();
        }

        public PrefabColliderStatisticsPage() : this(true)
        {
        }

        internal PrefabColliderStatisticsPage(bool restorePreferences) : this(new ColliderResultViewDefinition(), restorePreferences) { }

        private PrefabColliderStatisticsPage(ColliderResultViewDefinition resultViewDefinition, bool restorePreferences)
            : base(AuditMode.PrefabColliderStatistics, resultViewDefinition, restorePreferences)
        {
            m_resultViewDefinition = resultViewDefinition;
            if (restorePreferences) RestorePreferences();
            UpdateResultViewScope();
        }

        public bool TrySetTarget(UnityEngine.Object target, out string error)
        {
            if (!AssetWorkbenchNavigation.ValidateTarget(target, Mode, IsRunning || IsEditingBusy, out error)) return false;
            string path = AssetDatabase.GetAssetPath(target);
            bool folder = AssetDatabase.IsValidFolder(path);
            m_scope = folder ? AuditColliderScope.PrefabFolder : AuditColliderScope.SelectedPrefab;
            if (folder) m_folder = path;
            m_target = folder ? null : AssetDatabase.LoadAssetAtPath<GameObject>(path);
            ResetNavigationResult();
            UpdateResultViewScope();
            return true;
        }

        public override AuditPageId PageId => AuditPageId.Prefab;
        protected override string TargetName
        {
            get
            {
                switch (m_scope)
                {
                    case AuditColliderScope.SelectedPrefab:
                        return m_target != null ? m_target.name : string.Empty;
                    case AuditColliderScope.CurrentScene:
                        return SceneManager.GetActiveScene().name;
                    case AuditColliderScope.SelectedRoot:
                        return m_hierarchyRoot != null ? m_hierarchyRoot.name : string.Empty;
                    default:
                        return Path.GetFileName(m_folder);
                }
            }
        }

        protected override string TargetId => m_scope == AuditColliderScope.SelectedRoot
            ? AuditUtility.GetStableObjectId(m_hierarchyRoot)
            : AuditUtility.GetStableObjectId(m_target);

        protected override string ScopeDescription
        {
            get
            {
                switch (m_scope)
                {
                    case AuditColliderScope.SelectedPrefab:
                        return m_target != null ? AssetDatabase.GetAssetPath(m_target) : string.Empty;
                    case AuditColliderScope.CurrentScene:
                        return GetSceneDescription(SceneManager.GetActiveScene());
                    case AuditColliderScope.SelectedRoot:
                        return m_hierarchyRoot != null
                            ? $"{GetSceneDescription(m_hierarchyRoot.gameObject.scene)} | " +
                              AuditUtility.GetAssetRelativeHierarchyPath(m_hierarchyRoot)
                            : string.Empty;
                    default:
                        return m_folder;
                }
            }
        }

        protected override void DrawOptions()
        {
            bool scopeChanged = AuditScopeSelector.DrawRow("检查范围", ref m_scope,
                new[]
                {
                    AuditColliderScope.PrefabFolder,
                    AuditColliderScope.SelectedPrefab,
                    AuditColliderScope.CurrentScene,
                    AuditColliderScope.SelectedRoot
                },
                AuditScopeSelector.GetDisplayName,
                selectedScope =>
                {
                    if (selectedScope == AuditColliderScope.SelectedPrefab)
                    {
                        UnityEngine.Object newTarget = EditorGUILayout.ObjectField(GUIContent.none,
                            m_target, typeof(GameObject), false);
                        if (newTarget != m_target)
                        {
                            m_target = newTarget;
                            SaveTargetPreference();
                        }
                    }
                    else if (selectedScope == AuditColliderScope.PrefabFolder)
                    {
                        string previousFolder = m_folder;
                        AuditUtility.DrawAssetFolderField(ref m_folder, string.Empty, false);
                        if (!string.Equals(previousFolder, m_folder, StringComparison.Ordinal))
                        {
                            SaveFolderPreference(m_folder);
                        }
                    }
                    else if (selectedScope == AuditColliderScope.CurrentScene)
                    {
                        Scene scene = SceneManager.GetActiveScene();
                        using (new EditorGUI.DisabledScope(true))
                        {
                            EditorGUILayout.TextField(GetSceneDescription(scene));
                        }
                    }
                    else
                    {
                        GameObject previousRoot = m_hierarchyRoot != null
                            ? m_hierarchyRoot.gameObject
                            : null;
                        GameObject newRoot = EditorGUILayout.ObjectField(GUIContent.none,
                            previousRoot, typeof(GameObject), true) as GameObject;
                        if (newRoot != previousRoot)
                        {
                            m_hierarchyRoot = newRoot != null ? newRoot.transform : null;
                            SaveHierarchyRootPreference();
                        }
                    }
                });
            if (scopeChanged)
            {
                EditorPrefs.SetInt(GetPrefsKey(ScopeKey), (int)m_scope);
                UpdateResultViewScope();
            }

            bool newIncludeInactive = EditorGUILayout.ToggleLeft("包含禁用对象", m_includeInactive);
            if (newIncludeInactive != m_includeInactive)
            {
                m_includeInactive = newIncludeInactive;
                EditorPrefs.SetBool(GetPrefsKey(IncludeInactiveKey), m_includeInactive);
            }
        }

        protected override void DrawResultSummary()
        {
            m_sourceCount = CurrentResult.ColliderSummary.sourceCount;
            m_sourceWithColliderCount = CurrentResult.ColliderSummary.sourceWithColliderCount;
            m_colliderCount = CurrentResult.ColliderSummary.colliderCount;
            m_triggerOnCount = CurrentResult.ColliderSummary.triggerOnCount;
            m_triggerOffCount = CurrentResult.ColliderSummary.triggerOffCount;
            m_enabledColliderCount = CurrentResult.ColliderSummary.enabledColliderCount;
            m_disabledColliderCount = CurrentResult.ColliderSummary.disabledColliderCount;
            m_inactiveHierarchyCount = CurrentResult.ColliderSummary.inactiveHierarchyCount;
            m_rigidbodyCount = CurrentResult.ColliderSummary.rigidbodyCount;
            m_boxColliderCount = CurrentResult.ColliderSummary.boxColliderCount;
            m_sphereColliderCount = CurrentResult.ColliderSummary.sphereColliderCount;
            m_capsuleColliderCount = CurrentResult.ColliderSummary.capsuleColliderCount;
            m_meshColliderCount = CurrentResult.ColliderSummary.meshColliderCount;
            m_otherColliderCount = CurrentResult.ColliderSummary.otherColliderCount;
            string sourceSummary = IsPrefabScope
                ? $"Prefab {m_sourceCount}  含Collider {m_sourceWithColliderCount}"
                : $"场景对象 {m_sourceCount}  含Collider对象 {m_sourceWithColliderCount}";
            EditorGUILayout.LabelField(
                $"{sourceSummary}  Collider {m_colliderCount}  " +
                $"Is Trigger On {m_triggerOnCount}  Is Trigger Off {m_triggerOffCount}  Rigidbody {m_rigidbodyCount}",
                EditorStyles.miniBoldLabel);
            EditorGUILayout.LabelField(
                $"组件启用 {m_enabledColliderCount}  组件禁用 {m_disabledColliderCount}  层级禁用 {m_inactiveHierarchyCount}  " +
                $"Box {m_boxColliderCount}  " +
                $"Sphere {m_sphereColliderCount}  Capsule {m_capsuleColliderCount}  " +
                $"Mesh {m_meshColliderCount}  其他 {m_otherColliderCount}",
                EditorStyles.miniLabel);
        }

        protected override float ResultActionsHeight => IsPrefabScope ? 122f : 72f;

        protected override void DrawResultActions()
        {
            AuditResultItem item = SelectedResultItem;
            EditorGUILayout.Space(4f);
            EditorGUILayout.LabelField("处理选中结果", EditorStyles.boldLabel);

            if (!IsPrefabScope)
            {
                EditorGUILayout.HelpBox(
                    "当前检查范围仅支持统计、筛选、定位和导出，不修改场景对象或 Prefab Instance。",
                    MessageType.Info);
                return;
            }

            if (ResultViewMode == AuditResultViewMode.PrefabSummary)
            {
                ColliderBatchPlan plan = BuildCheckedPrefabBatchPlan();
                bool hasCheckedPrefabs = CheckedResultItems.Count > 0;
                bool batchCanApply = !IsRunning && !IsEditingBusy && hasCheckedPrefabs &&
                                     plan.TriggerOnCount > 0;
                if (!hasCheckedPrefabs)
                {
                    EditorGUILayout.HelpBox("请先勾选一个或多个 Prefab 汇总行，再批量处理当前筛选命中的 Collider。",
                        MessageType.Info);
                }
                else
                {
                    EditorGUILayout.HelpBox(
                        $"本次将处理当前筛选命中的 Is Trigger On Collider：{plan.TriggerOnCount} 个；" +
                        $"去重后实际修改源 Collider：{plan.Targets.Count} 个。汇总行不会直接作为单条组件修改。",
                        MessageType.Info);
                }

                var batchButtonContent = new GUIContent("预览关闭选中 Prefab 中筛选命中的 Is Trigger",
                    "先展开当前筛选命中的明细 Collider，重新校验后按源 Prefab 分组修改 Is Trigger On → Off。");
                using (new EditorGUI.DisabledScope(!batchCanApply))
                {
                    if (GUILayout.Button(batchButtonContent, GUILayout.Height(24f)))
                    {
                        ApplyCheckedPrefabTriggersOff();
                    }
                }

                if (GUILayout.Button("切换到明细视图查看 Collider", GUILayout.Height(20f)))
                {
                    TrySetResultViewMode(AuditResultViewMode.Detail);
                }
                return;
            }

            if (item == null)
            {
                EditorGUILayout.HelpBox("选择一条 Is Trigger 为 On 的 Collider 结果后，可在确认影响范围后关闭该配置。",
                    MessageType.Info);
            }
            else
            {
                string sourcePath = string.IsNullOrEmpty(item.EditAssetPath) ? item.AssetPath : item.EditAssetPath;
                string sourceHierarchy = string.IsNullOrEmpty(item.EditHierarchyPath)
                    ? item.HierarchyPath
                    : item.EditHierarchyPath;
                string sourceDescription = $"扫描来源：{item.AssetPath}\n实际修改源：{sourcePath}\n" +
                                           $"源物体路径：{sourceHierarchy}\n" +
                                           $"组件：{item.ComponentType} [{item.ComponentIndex}]";
                MessageType messageType = string.IsNullOrEmpty(item.EditWarning)
                    ? MessageType.Info
                    : MessageType.Warning;
                EditorGUILayout.HelpBox(string.IsNullOrEmpty(item.EditWarning)
                    ? sourceDescription
                    : sourceDescription + "\n" + item.EditWarning, messageType);
            }

            var buttonContent = new GUIContent("预览关闭选中 Collider 的 Is Trigger",
                "仅执行 Is Trigger: On → Off。Nested Prefab 将直接修改源资源，影响所有引用该源 Prefab 的资源。");
            bool canApply = !IsRunning && !IsEditingBusy && item != null && item.IsTrigger && item.CanEdit;
            using (new EditorGUI.DisabledScope(!canApply))
            {
                if (GUILayout.Button(buttonContent, GUILayout.Height(24f)))
                {
                    ApplyTriggerOff(item);
                }
            }
        }

        protected override bool ValidateInput(out string error)
        {
            string targetPath = AssetDatabase.GetAssetPath(m_target);
            if (m_scope == AuditColliderScope.SelectedPrefab &&
                (string.IsNullOrEmpty(targetPath) || !IsValidPrefabPath(targetPath)))
            {
                error = "选中 Prefab 范围必须指定有效的 Prefab。";
                return false;
            }

            string validFolder = m_folder;
            if (m_scope == AuditColliderScope.PrefabFolder &&
                (!AuditScanUtility.TryNormalizeAssetFolder(m_folder, out validFolder) ||
                 !AssetDatabase.IsValidFolder(validFolder)))
            {
                error = "Prefab扫描目录不存在或不是有效的 Project 目录。";
                return false;
            }
            if (m_scope == AuditColliderScope.PrefabFolder)
            {
                m_folder = validFolder;
            }

            if (m_scope == AuditColliderScope.CurrentScene &&
                !IsValidLoadedScene(SceneManager.GetActiveScene()))
            {
                error = "当前没有有效且已加载的激活场景。";
                return false;
            }

            if (m_scope == AuditColliderScope.SelectedRoot &&
                !IsValidHierarchyRoot(m_hierarchyRoot))
            {
                error = "选中节点及子节点范围必须指定已加载场景中的 Hierarchy 节点。";
                return false;
            }

            EditorPrefs.SetInt(GetPrefsKey(ScopeKey), (int)m_scope);
            SaveTargetPreference();
            SaveFolderPreference(m_folder);
            SaveHierarchyRootPreference();
            UpdateResultViewScope();
            error = null;
            return true;
        }









        private void ApplyTriggerOff(AuditResultItem selectedItem) => OpenColliderPreview(new[] { selectedItem });

        private ColliderBatchPlan BuildCheckedPrefabBatchPlan()
        {
            var plan = new ColliderBatchPlan { PrefabCount = CheckedResultItems.Count };
            var snapshot = CreateCheckedResultSnapshot();
            if (snapshot?.TextDetailItems == null) return plan;
            foreach (var group in snapshot.TextDetailItems.Where(item => item != null && item.ResultType == "Collider" && item.IsTrigger)
                         .GroupBy(BuildEditTargetKey, StringComparer.Ordinal))
            {
                var target = new ColliderBatchTarget(group.First());
                target.EvidenceItems.AddRange(group.Skip(1));
                plan.Targets.Add(target); plan.TriggerOnCount += group.Count();
            }
            return plan;
        }

        private void ApplyCheckedPrefabTriggersOff() => OpenColliderPreview(BuildCheckedPrefabBatchPlan().Targets.Select(target => target.Primary));

        private static void OpenColliderPreview(IEnumerable<AuditResultItem> items)
        {
            try
            {
                var status = StartTriggerOffPreview(items, out var parameters);
                AssetProbeWindow.OpenOperation("collider_trigger_off", parameters, status.operationTaskId);
            }
            catch (Exception error)
            {
                PackageDiagnostics.LogException("AssetProbe", error);
                AssetProbeScrollableDialog.ShowDialog("Collider 预览失败", error.Message);
            }
        }

        internal static AssetOperationStatus StartTriggerOffPreview(IEnumerable<AuditResultItem> items, out ColliderTriggerOffParameters parameters)
        {
            var targets = items?.Where(item => item != null).ToArray() ?? Array.Empty<AuditResultItem>();
            if (targets.Length == 0 || targets.Any(item => !item.CanEdit || !item.IsTrigger || string.IsNullOrEmpty(item.EditObjectId)))
                throw new InvalidOperationException("请重新扫描并选择具有稳定源字段身份的 Is Trigger On Collider。");
            parameters = new ColliderTriggerOffParameters {
                paths = targets.Select(item => item.EditAssetPath).Distinct(StringComparer.Ordinal).ToArray(), recursive = false,
                fields = targets.GroupBy(BuildEditTargetKey, StringComparer.Ordinal).Select(group => new AssetFieldTarget {
                    assetPath = group.First().EditAssetPath, objectId = group.First().EditObjectId, propertyPath = "m_IsTrigger" }).ToArray()
            };
            return AssetOperationService.Preview(new AssetOperationRequest { requestId = Guid.NewGuid().ToString("N"), operationId = "collider_trigger_off", parametersJson = AssetExecutionJson.Write(parameters) });
        }

        private void ResetStatistics()
        {
            m_sourceCount = 0;
            m_sourceWithColliderCount = 0;
            m_colliderCount = 0;
            m_triggerOnCount = 0;
            m_triggerOffCount = 0;
            m_enabledColliderCount = 0;
            m_disabledColliderCount = 0;
            m_inactiveHierarchyCount = 0;
            m_rigidbodyCount = 0;
            m_boxColliderCount = 0;
            m_sphereColliderCount = 0;
            m_capsuleColliderCount = 0;
            m_meshColliderCount = 0;
            m_otherColliderCount = 0;
        }

        protected override void ResetPageState()
        {
            ResetStatistics();
        }

        private void RestorePreferences()
        {
            m_folder = RestoreFolderPreference();
            m_target = RestoreTargetPreference();
            m_hierarchyRoot = AuditEditorPrefs.GetSceneTransform(
                AuditEditorPrefs.Scope(AuditMode.PrefabColliderStatistics),
                HierarchyRootPreferenceField);
            int savedScope = EditorPrefs.GetInt(GetPrefsKey(ScopeKey),
                IsValidPrefabPath(AssetDatabase.GetAssetPath(m_target))
                    ? (int)AuditColliderScope.SelectedPrefab
                    : (int)AuditColliderScope.PrefabFolder);
            m_scope = Enum.IsDefined(typeof(AuditColliderScope), savedScope)
                ? (AuditColliderScope)savedScope
                : AuditColliderScope.PrefabFolder;
            if (m_scope == AuditColliderScope.SelectedPrefab &&
                !IsValidPrefabPath(AssetDatabase.GetAssetPath(m_target)))
            {
                m_scope = AuditColliderScope.PrefabFolder;
                EditorPrefs.SetInt(GetPrefsKey(ScopeKey), (int)m_scope);
            }
            else if (m_scope == AuditColliderScope.SelectedRoot &&
                     !IsValidHierarchyRoot(m_hierarchyRoot))
            {
                m_scope = IsValidLoadedScene(SceneManager.GetActiveScene())
                    ? AuditColliderScope.CurrentScene
                    : AuditColliderScope.PrefabFolder;
                EditorPrefs.SetInt(GetPrefsKey(ScopeKey), (int)m_scope);
            }
            m_includeInactive = EditorPrefs.GetBool(GetPrefsKey(IncludeInactiveKey), true);
        }

        private bool IsPrefabScope =>
            m_scope == AuditColliderScope.PrefabFolder ||
            m_scope == AuditColliderScope.SelectedPrefab;

        private void UpdateResultViewScope()
        {
            m_resultViewDefinition.SetSupportsPrefabSummary(IsPrefabScope);
            if (CurrentResult.ResultViewDefinition is ColliderResultViewDefinition currentDefinition)
            {
                currentDefinition.SetSupportsPrefabSummary(IsPrefabScope);
            }
            if (!IsPrefabScope)
            {
                TrySetResultViewMode(AuditResultViewMode.Detail);
            }
            RefreshResultView();
        }

        private void SaveHierarchyRootPreference()
        {
            AuditEditorPrefs.SetSceneTransform(
                AuditEditorPrefs.Scope(AuditMode.PrefabColliderStatistics),
                HierarchyRootPreferenceField, m_hierarchyRoot);
        }

        private static bool IsValidHierarchyRoot(Transform transform)
        {
            return transform != null &&
                   !EditorUtility.IsPersistent(transform) &&
                   IsValidLoadedScene(transform.gameObject.scene);
        }

        private static bool IsValidLoadedScene(Scene scene)
        {
            return scene.IsValid() && scene.isLoaded;
        }

        private static string GetSceneDescription(Scene scene)
        {
            if (!scene.IsValid()) return "无有效场景";
            return string.IsNullOrEmpty(scene.path) ? scene.name : $"{scene.name} ({scene.path})";
        }

        private static string RestoreFolderPreference()
        {
            string guid = EditorPrefs.GetString(GetPrefsKey(ScanFolderGuidKey), string.Empty);
            string path = ResolveValidFolder(guid);
            if (string.IsNullOrEmpty(path))
            {
                path = ValidateFolder(EditorPrefs.GetString(GetPrefsKey(ScanFolderPathKey), string.Empty));
            }

            if (!string.IsNullOrEmpty(path))
            {
                SaveFolderPreference(path);
                return path;
            }

            DeleteFolderPreference();
            return GetSafeDefaultFolder();
        }

        private static UnityEngine.Object RestoreTargetPreference()
        {
            string guid = EditorPrefs.GetString(GetPrefsKey(TargetGuidKey), string.Empty);
            string path = string.IsNullOrEmpty(guid) ? string.Empty : AssetDatabase.GUIDToAssetPath(guid);
            UnityEngine.Object target = LoadValidTarget(path);
            if (target == null)
            {
                path = EditorPrefs.GetString(GetPrefsKey(TargetPathKey), string.Empty);
                target = LoadValidTarget(path);
            }

            if (target != null)
            {
                SaveTargetPreference(target);
                return target;
            }

            DeleteTargetPreference();
            return null;
        }

        private static string ResolveValidFolder(string guid)
        {
            return string.IsNullOrEmpty(guid)
                ? string.Empty
                : ValidateFolder(AssetDatabase.GUIDToAssetPath(guid));
        }

        private static string ValidateFolder(string folder)
        {
            if (string.IsNullOrWhiteSpace(folder)) return string.Empty;
            if (!AuditScanUtility.TryNormalizeAssetFolder(folder, out string normalized)) return string.Empty;
            return AssetDatabase.IsValidFolder(normalized) ? normalized : string.Empty;
        }

        private static string GetSafeDefaultFolder()
        {
            string folder = ValidateFolder(AuditConfigStore.DefaultScanFolder);
            return string.IsNullOrEmpty(folder) ? "Assets" : folder;
        }

        private static UnityEngine.Object LoadValidTarget(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;
            string validFolder = ValidateFolder(path);
            if (!string.IsNullOrEmpty(validFolder)) return AssetDatabase.LoadMainAssetAtPath(validFolder);
            if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) return null;
            return AssetDatabase.LoadAssetAtPath<GameObject>(path);
        }

        private void SaveTargetPreference()
        {
            SaveTargetPreference(m_target);
        }

        private static void SaveTargetPreference(UnityEngine.Object target)
        {
            string path = target != null ? AssetDatabase.GetAssetPath(target) : string.Empty;
            if (LoadValidTarget(path) == null)
            {
                DeleteTargetPreference();
                return;
            }

            EditorPrefs.SetString(GetPrefsKey(TargetGuidKey), AssetDatabase.AssetPathToGUID(path));
            EditorPrefs.SetString(GetPrefsKey(TargetPathKey), path);
        }

        private static void SaveFolderPreference(string folder)
        {
            string validFolder = ValidateFolder(folder);
            if (string.IsNullOrEmpty(validFolder)) return;

            EditorPrefs.SetString(GetPrefsKey(ScanFolderGuidKey), AssetDatabase.AssetPathToGUID(validFolder));
            EditorPrefs.SetString(GetPrefsKey(ScanFolderPathKey), validFolder);
        }

        private static void DeleteFolderPreference()
        {
            EditorPrefs.DeleteKey(GetPrefsKey(ScanFolderGuidKey));
            EditorPrefs.DeleteKey(GetPrefsKey(ScanFolderPathKey));
        }

        private static void DeleteTargetPreference()
        {
            EditorPrefs.DeleteKey(GetPrefsKey(TargetGuidKey));
            EditorPrefs.DeleteKey(GetPrefsKey(TargetPathKey));
        }

        private static string GetPrefsKey(string field)
        {
            string projectPath = (Directory.GetParent(Application.dataPath)?.FullName ?? Application.dataPath)
                .Replace('\\', '/').TrimEnd('/').ToLowerInvariant();
            return PrefsKeyPrefix + Hash128.Compute(projectPath) + "." + field;
        }

        protected override AuditRequest CaptureRequest()
        {
            return new AuditRequest
            {
                mode = Mode.ToString(),
                rules = AuditConfigStore.ActiveTemplate.Clone(AuditConfigStore.ActiveTemplate.Name),
                indexSettings = AuditConfigStore.DependencyIndexSettings.Clone(),
                folder = m_folder,
                includeInactive = m_includeInactive,
                targetAssetPath = AssetDatabase.GetAssetPath(m_target),
                targetGlobalObjectId = AuditRequestIdentity.GlobalId(m_target),
                rootGlobalObjectId = AuditRequestIdentity.GlobalId(m_hierarchyRoot),
                scope = m_scope.ToString()
            };
        }
    }
}
