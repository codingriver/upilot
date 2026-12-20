using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    public sealed class StatisticsAuditPage : AuditPageBase
    {
        private AuditMode[] m_availableModes = Array.Empty<AuditMode>();
        private string[] m_availableNames = Array.Empty<string>();
        private int m_selectedResult;
        private AuditMode m_selectedModePreference;

        public StatisticsAuditPage(AuditMode mode) : base(mode)
        {
            m_selectedModePreference = AuditEditorPrefs.GetEnum(AuditEditorPrefs.Scope(Mode),
                "SelectedAuditMode", AuditMode.DirectDependency);
        }

        public override AuditPageId PageId => AuditPageId.Statistics;
        protected override string TargetName => Mode == AuditMode.CurrentResultStatistics && m_availableNames.Length > 0
            ? m_availableNames[Mathf.Clamp(m_selectedResult, 0, m_availableNames.Length - 1)]
            : "当前会话";
        protected override string ScopeDescription => "已有审计结果";

        protected override void DrawOptions()
        {
            RefreshAvailableResults();
            if (Mode == AuditMode.CurrentResultStatistics)
            {
                if (m_availableNames.Length == 0)
                {
                    EditorGUILayout.HelpBox("暂无其他审计结果，请先执行任一检查。", MessageType.Info);
                }
                else
                {
                    int previousResult = m_selectedResult;
                    m_selectedResult = EditorGUILayout.Popup("数据来源",
                        Mathf.Clamp(m_selectedResult, 0, m_availableNames.Length - 1), m_availableNames);
                    if (previousResult != m_selectedResult) SavePagePreferences();
                }
            }
            else
            {
                EditorGUILayout.LabelField($"当前会话已执行 {AuditSessionStore.All.Count} 个审计任务");
                if (GUILayout.Button("清除会话记录", GUILayout.Width(110f))) AuditSessionStore.Clear();
            }
        }

        protected override bool ValidateInput(out string error)
        {
            RefreshAvailableResults();
            if (Mode == AuditMode.CurrentResultStatistics && m_availableModes.Length == 0)
            {
                error = "暂无可统计的审计结果。";
                return false;
            }
            error = null;
            return true;
        }

        protected override void SavePagePreferences()
        {
            if (Mode != AuditMode.CurrentResultStatistics || m_availableModes.Length == 0) return;
            AuditMode selectedMode = m_availableModes[Mathf.Clamp(m_selectedResult, 0, m_availableModes.Length - 1)];
            m_selectedModePreference = selectedMode;
            AuditEditorPrefs.SetEnum(AuditEditorPrefs.Scope(Mode), "SelectedAuditMode", selectedMode);
        }

        protected override IEnumerable<AuditResultItem> Scan()
        {
            if (Mode == AuditMode.SessionStatistics)
            {
                IReadOnlyList<AuditSessionRecord> records = AuditSessionStore.All;
                for (int i = 0; i < records.Count; i++)
                {
                    AuditSessionRecord record = records[i];
                    Progress = records.Count == 0 ? 1f : (i + 1f) / records.Count;
                    yield return new AuditResultItem
                    {
                        Id = $"{record.Time}|{record.Mode}|{i}",
                        Status = AuditResultStatus.Info,
                        ResultType = AuditNames.GetTitle(record.Mode),
                        Name = record.TargetName,
                        Count = record.ResultCount,
                        Detail = $"执行时间 {record.Time}，耗时 {record.ElapsedSeconds:F2}s"
                    };
                }
                yield break;
            }

            AuditMode selectedMode = m_availableModes[Mathf.Clamp(m_selectedResult, 0, m_availableModes.Length - 1)];
            AuditResultSet source = AuditResultRepository.Get(selectedMode);
            if (source == null) yield break;

            List<IGrouping<string, AuditResultItem>> groups = source.Items
                .GroupBy(item => string.IsNullOrEmpty(item.ResultType) ? "未分类" : item.ResultType)
                .OrderByDescending(group => group.Count())
                .ToList();
            for (int i = 0; i < groups.Count; i++)
            {
                IGrouping<string, AuditResultItem> group = groups[i];
                int errors = group.Count(item => item.Status == AuditResultStatus.Error);
                int warnings = group.Count(item => item.Status == AuditResultStatus.Warning);
                Progress = groups.Count == 0 ? 1f : (i + 1f) / groups.Count;
                yield return new AuditResultItem
                {
                    Id = $"{selectedMode}|{group.Key}",
                    Status = errors > 0 ? AuditResultStatus.Error : warnings > 0 ? AuditResultStatus.Warning : AuditResultStatus.Info,
                    ResultType = "结果分类",
                    Name = group.Key,
                    Count = group.Count(),
                    Detail = $"错误 {errors}，警告 {warnings}，占比 {(source.Items.Count == 0 ? 0f : group.Count() * 100f / source.Items.Count):F1}%"
                };
            }
        }

        private void RefreshAvailableResults()
        {
            var available = AuditResultRepository.All
                .Where(pair => pair.Key != AuditMode.CurrentResultStatistics && pair.Key != AuditMode.SessionStatistics && pair.Value != null)
                .OrderBy(pair => AuditNames.GetTitle(pair.Key))
                .ToList();
            m_availableModes = available.Select(pair => pair.Key).ToArray();
            m_availableNames = available.Select(pair => $"{AuditNames.GetTitle(pair.Key)} ({pair.Value.Items.Count})").ToArray();
            int preferredIndex = Array.IndexOf(m_availableModes, m_selectedModePreference);
            m_selectedResult = preferredIndex >= 0
                ? preferredIndex
                : Mathf.Clamp(m_selectedResult, 0, Mathf.Max(0, m_availableModes.Length - 1));
        }
    }
}
