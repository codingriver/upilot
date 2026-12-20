using System;
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class UITextAuditScanner : AuditScanner
    {

        private enum Scope
        {
            CurrentScene,
            LoadedScenes,
            SelectedRoot,
            PrefabFolder,
            SelectedPrefab
        }

        private sealed class TextRecord
        {
            public string Id;
            public string Text;
            public string AssetPath;
            public string ScenePath;
            public string SceneName;
            public string HierarchyPath;
            public string ComponentType;
            public bool Active;
            public bool Enabled;
            public bool HasLocalizationMarker;
            public GameObject SceneObject;
        }

        private Scope m_scope = Scope.CurrentScene;
        private Transform m_root;
        private GameObject m_prefab;
        private string m_prefabFolder = "Assets";
        private bool m_includeInactive = true;
        private bool m_includeTmp = true;
        private bool m_checkHardcoded = true;
        private bool m_checkEmpty = true;
        private bool m_checkDuplicate = true;
        private bool m_checkDisabled = true;
        private bool m_ignoreNumericOnly = true;
        private int m_maxLength = 80;
        private string m_localizationComponents = "LocalizeStringEvent,LocalizedText,LocalizationText";
        private string m_localizationKeyRegex = string.Empty;
        private Regex m_compiledKeyRegex;

        internal UITextAuditScanner(AuditRequest request, AuditResultSet result) : base(request, result)
        {
            m_prefabFolder = request.folder;
            m_includeInactive = request.includeInactive;
            m_includeTmp = request.includeTmp;
            m_checkHardcoded = request.checkHardcoded;
            m_checkEmpty = request.checkEmpty;
            m_checkDuplicate = request.checkDuplicate;
            m_checkDisabled = request.checkDisabled;
            m_ignoreNumericOnly = request.ignoreNumericOnly;
            m_maxLength = request.maxLength;
            m_localizationComponents = request.localizationComponents;
            m_localizationKeyRegex = request.localizationKeyRegex;
            m_prefab = ResolveTarget(request) as GameObject;
            m_root = ResolveRoot(request);
            m_scope = (Scope)Enum.Parse(typeof(Scope), request.scope);
            m_compiledKeyRegex = CompileRegex(request.localizationKeyRegex);
        }
        internal override IEnumerable<AuditResultItem> Scan()
        {
            var records = new List<TextRecord>();
            HashSet<string> localizationComponents = ParseSet(m_localizationComponents);

            if (m_scope == Scope.PrefabFolder || m_scope == Scope.SelectedPrefab)
            {
                ProgressText = m_scope == Scope.SelectedPrefab
                    ? $"正在准备目标 Prefab：{AssetDatabase.GetAssetPath(m_prefab)}"
                    : $"正在收集 Prefab：{m_prefabFolder}";
                yield return YieldHeartbeat(ProgressText, 0f);
                List<string> prefabs = Assets.FindPrefabPaths(
                        m_scope == Scope.SelectedPrefab ? m_prefab : null, m_prefabFolder)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                for (int i = 0; i < prefabs.Count; i++)
                {
                    if (IsCancellationRequested) yield break;
                    string prefabPath = prefabs[i];
                    ProgressText = $"正在加载 Prefab：{prefabPath}";
                    if (!PrefabAssetScope.TryOpen(prefabPath, ScanReport, out PrefabAssetScope scope))
                    {
                        continue;
                    }

                    using (scope)
                    {
                        GameObject root = scope.Root;
                        foreach (var heartbeat in CollectRecords(root.GetComponentsInChildren<Transform>(m_includeInactive)
                            .Select(transform => transform.gameObject), prefabPath, root.transform,
                            localizationComponents, records)) yield return heartbeat;
                    }

                    Progress = prefabs.Count == 0 ? 0.5f : (i + 1f) / prefabs.Count * 0.5f;
                    ProgressText = $"正在收集 Prefab 文本 {i + 1}/{prefabs.Count}";
                    if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                }
            }
            else
            {
                bool allLoaded = m_scope == Scope.LoadedScenes;
                Transform selectedRoot = m_scope == Scope.SelectedRoot ? m_root : null;
                List<GameObject> objects = Assets.EnumerateSceneGameObjects(selectedRoot, allLoaded, m_includeInactive)
                    .Distinct().ToList();
                foreach (var heartbeat in CollectRecords(objects, string.Empty, selectedRoot, localizationComponents, records)) yield return heartbeat;
                yield return YieldHeartbeat($"已收集 {records.Count} 个文本组件", 0.5f);
            }

            for (int i = 0; i < records.Count; i++)
            {
                if (IsCancellationRequested) yield break;
                TextRecord record = records[i];
                bool empty = string.IsNullOrWhiteSpace(record.Text);
                if (m_checkEmpty && empty)
                {
                    yield return CreateItem(record, "空文本", AuditResultStatus.Info, "文本内容为空");
                }
                if (m_checkDisabled && !record.Enabled)
                {
                    yield return CreateItem(record, "禁用文本组件", AuditResultStatus.Info, Preview(record.Text));
                }
                if (m_maxLength > 0 && !empty && record.Text.Length > m_maxLength)
                {
                    yield return CreateItem(record, "文本过长", AuditResultStatus.Warning,
                        $"长度 {record.Text.Length}，上限 {m_maxLength}：{Preview(record.Text)}");
                }
                if (m_checkHardcoded && !empty && !record.HasLocalizationMarker &&
                    !(m_ignoreNumericOnly && IsNumeric(record.Text)))
                {
                    yield return CreateItem(record, "疑似硬编码", AuditResultStatus.Warning, Preview(record.Text));
                }

                Progress = records.Count == 0 ? 0.9f : 0.5f + (i + 1f) / records.Count * 0.4f;
                ProgressText = $"正在检查文本 {i + 1}/{records.Count}";
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
            }

            if (m_checkDuplicate)
            {
                List<IGrouping<string, TextRecord>> duplicates = records
                    .Where(record => !string.IsNullOrWhiteSpace(record.Text))
                    .GroupBy(record => record.Text.Trim(), StringComparer.Ordinal)
                    .Where(group => group.Count() > 1)
                    .OrderByDescending(group => group.Count()).ToList();
                for (int i = 0; i < duplicates.Count; i++)
                {
                    IGrouping<string, TextRecord> group = duplicates[i];
                    TextRecord first = group.First();
                    AuditResultItem item = CreateItem(first, "重复文本", AuditResultStatus.Info,
                        $"重复 {group.Count()} 次：{Preview(group.Key)}");
                    item.Count = group.Count();
                    item.Id = $"Duplicate|{group.Key}|{group.Count()}";
                    yield return item;
                }
            }
            Progress = 1f;
        }


        private IEnumerable<AuditResultItem> CollectRecords(IEnumerable<GameObject> objects, string assetPath, Transform root,
            HashSet<string> localizationComponents, ICollection<TextRecord> records)
        {
            foreach (GameObject gameObject in objects)
            {
                if (IsCancellationRequested) yield break;
                if (ShouldYieldHeartbeat()) yield return YieldHeartbeat();
                Component[] components = gameObject.GetComponents<Component>();
                bool localizationMarker = HasLocalizationComponent(components, localizationComponents);
                for (int i = 0; i < components.Length; i++)
                {
                    Component component = components[i];
                    if (component == null || !IsTextComponent(component)) continue;
                    if (!TryReadText(component, out string text)) continue;

                    string hierarchy = root != null
                        ? GetRelativePath(gameObject.transform, root)
                        : AuditUtility.GetAssetRelativeHierarchyPath(gameObject.transform);
                    records.Add(new TextRecord
                    {
                        Id = $"{assetPath}|{hierarchy}|{component.GetType().FullName}|{i}",
                        Text = text ?? string.Empty,
                        AssetPath = assetPath,
                        ScenePath = string.IsNullOrEmpty(assetPath) ? gameObject.scene.path : string.Empty,
                        SceneName = string.IsNullOrEmpty(assetPath) ? gameObject.scene.name : string.Empty,
                        HierarchyPath = hierarchy,
                        ComponentType = component.GetType().FullName,
                        Active = gameObject.activeInHierarchy,
                        Enabled = !(component is Behaviour behaviour) || behaviour.enabled,
                        HasLocalizationMarker = localizationMarker ||
                                                (m_compiledKeyRegex != null && m_compiledKeyRegex.IsMatch(text ?? string.Empty)),
                        SceneObject = string.IsNullOrEmpty(assetPath) ? gameObject : null
                    });
                }
            }
        }


        private bool IsTextComponent(Component component)
        {
            if (UiProvider != null && UiProvider.IsText(component)) return true;
            if (!m_includeTmp) return false;
            Type type = component.GetType();
            while (type != null)
            {
                if (string.Equals(type.FullName, "TMPro.TMP_Text", StringComparison.Ordinal)) return true;
                type = type.BaseType;
            }
            return false;
        }


        private bool TryReadText(Component component, out string text)
        {
            text = null;
            if (UiProvider != null && UiProvider.TryReadText(component, out text)) return true;

            try
            {
                var serializedObject = new SerializedObject(component);
                SerializedProperty property = serializedObject.FindProperty("m_text") ??
                                              serializedObject.FindProperty("m_Text");
                if (property != null && property.propertyType == SerializedPropertyType.String)
                {
                    text = property.stringValue;
                    return true;
                }
            }
            catch (Exception exception)
            {
                PackageDiagnostics.LogException("AssetProbe", exception);
                throw;
            }
            RecordCoverageGap(CurrentResult, "text_property_unavailable:" + component.GetType().FullName,
                "已识别文本组件但没有可读取的 m_text/m_Text 字段，覆盖不完整：" + component.GetType().FullName);
            text = string.Empty;
            return false;
        }


        private static bool HasLocalizationComponent(IEnumerable<Component> components, HashSet<string> markers)
        {
            if (markers.Count == 0) return false;
            foreach (Component component in components)
            {
                if (component == null) continue;
                string typeName = component.GetType().FullName ?? component.GetType().Name;
                if (markers.Any(marker => typeName.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)) return true;
            }
            return false;
        }


        private static AuditResultItem CreateItem(TextRecord record, string resultType,
            AuditResultStatus status, string detail)
        {
            var item = new AuditResultItem
            {
                Id = $"{resultType}|{record.Id}",
                Status = status,
                ResultType = resultType,
                Name = string.IsNullOrEmpty(record.SceneName) ? Path.GetFileNameWithoutExtension(record.AssetPath) : record.SceneName,
                AssetPath = record.AssetPath,
                ScenePath = record.ScenePath,
                SceneName = record.SceneName,
                HierarchyPath = record.HierarchyPath,
                ComponentType = record.ComponentType,
                PropertyPath = "text",
                Active = record.Active,
                Enabled = record.Enabled,
                Detail = detail,
                Object = record.SceneObject
            };
            if (record.SceneObject != null)
            {
                AuditUtility.FillStableIds(item, record.SceneObject);
                item.Id = $"{resultType}|{item.GlobalObjectId}|{record.ComponentType}|{record.Id}";
            }
            return item;
        }


        private static HashSet<string> ParseSet(string value)
        {
            return new HashSet<string>((value ?? string.Empty)
                .Split(new[] { ',', ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim()).Where(item => item.Length > 0), StringComparer.OrdinalIgnoreCase);
        }


        private static bool IsNumeric(string value)
        {
            return decimal.TryParse(value.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out _) ||
                   decimal.TryParse(value.Trim(), NumberStyles.Number, CultureInfo.CurrentCulture, out _);
        }


        private static string Preview(string value)
        {
            value = (value ?? string.Empty).Replace("\r", "\\r").Replace("\n", "\\n");
            return value.Length <= 120 ? value : value.Substring(0, 117) + "...";
        }


        private static string GetRelativePath(Transform transform, Transform root)
        {
            var names = new Stack<string>();
            Transform current = transform;
            while (current != null)
            {
                names.Push(current.name);
                if (current == root) break;
                current = current.parent;
            }
            return string.Join("/", names);
        }
    }
}
