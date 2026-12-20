using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Captures IMGUI layout snapshots by reflecting into GUILayoutUtility internals.
    /// </summary>
    public static class ImguiSnapshotCapture
    {
        private static readonly BindingFlags NonPublicInstance = BindingFlags.NonPublic | BindingFlags.Instance;
        private static readonly BindingFlags NonPublicStatic = BindingFlags.NonPublic | BindingFlags.Static;

        // Cached reflection members to avoid repeated lookups
        private static FieldInfo _guiLayoutUtilityCurrentField;
        private static FieldInfo _guiLayoutGroupEntriesField;
        private static FieldInfo _guiLayoutEntryRectField;
        private static FieldInfo _guiLayoutEntryStyleField;
        private static FieldInfo _guiLayoutEntryTextField;
        private static FieldInfo _guiLayoutGroupNameField;
        private static Type _guiLayoutUtilityType;
        private static Type _guiLayoutGroupType;
        private static Type _guiLayoutEntryType;

        private static bool _reflectionInitialized;

        /// <summary>
        /// Attempts to capture the current IMGUI layout state from the given window.
        /// Returns null if reflection fails or the window has no IMGUI content.
        /// </summary>
        public static ImguiSnapshot Capture(EditorWindow window)
        {
            if (window == null)
                return null;

            if (!_reflectionInitialized)
            {
                if (!InitializeReflection())
                    return null;
            }

            var snapshot = new ImguiSnapshot
            {
                CapturedAt = DateTimeOffset.UtcNow,
                SourceWindow = window,
            };

            try
            {
                object current = _guiLayoutUtilityCurrentField?.GetValue(null);
                if (current == null)
                    return snapshot; // empty snapshot

                object topLevel = current.GetType().GetField("topLevel", NonPublicInstance)?.GetValue(current);
                if (topLevel != null)
                {
                    TraverseLayoutGroup(topLevel, snapshot.Entries, depth: 0, groupName: "root");
                }
            }
            catch (Exception ex)
            {
                FlowStepDiagnostics.Capture().Exception(new InvalidOperationException("[UPilot Flow] IMGUI snapshot capture failed.", ex));
            }

            // Assign global indices after full capture
            for (int i = 0; i < snapshot.Entries.Count; i++)
                snapshot.Entries[i].GlobalIndex = i;

            return snapshot;
        }

        private static void TraverseLayoutGroup(object group, List<ImguiSnapshotEntry> results, int depth, string groupName)
        {
            if (group == null) return;

            var entriesList = _guiLayoutGroupEntriesField?.GetValue(group) as IList;
            if (entriesList == null) return;

            // Try to read group-level name/style for grouping context
            string currentGroupName = groupName;
            var groupStyle = _guiLayoutEntryStyleField?.GetValue(group);
            if (groupStyle != null)
            {
                string styleName = groupStyle.GetType().GetProperty("name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(groupStyle) as string;
                if (!string.IsNullOrEmpty(styleName) && styleName != "null")
                    currentGroupName = styleName;
            }

            foreach (object entry in entriesList)
            {
                if (entry == null) continue;

                // Check if this entry is itself a group
                bool isGroup = _guiLayoutGroupType != null && _guiLayoutGroupType.IsAssignableFrom(entry.GetType());

                if (isGroup)
                {
                    TraverseLayoutGroup(entry, results, depth + 1, currentGroupName);
                }
                else
                {
                    var snapshotEntry = ExtractEntry(entry, depth, currentGroupName);
                    if (snapshotEntry != null)
                        results.Add(snapshotEntry);
                }
            }
        }

        private static ImguiSnapshotEntry ExtractEntry(object entry, int depth, string groupName)
        {
            try
            {
                var rect = (Rect)(_guiLayoutEntryRectField?.GetValue(entry) ?? new Rect());
                var style = _guiLayoutEntryStyleField?.GetValue(entry);
                string styleName = null;
                string text = null;

                if (style != null)
                {
                    styleName = style.GetType().GetProperty("name", BindingFlags.Public | BindingFlags.Instance)?.GetValue(style) as string;

                    // Try to extract text from style or entry internals
                    // GUILayoutEntry does not expose text publicly, but some subclasses do
                    var textProp = entry.GetType().GetProperty("text", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                    if (textProp != null)
                    {
                        text = textProp.GetValue(entry) as string;
                    }
                    else
                    {
                        var textField = entry.GetType().GetField("text", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                        if (textField != null)
                            text = textField.GetValue(entry) as string;
                    }
                    if (string.IsNullOrEmpty(text))
                    {
                        var mTextField = entry.GetType().GetField("m_Text", BindingFlags.Public | BindingFlags.Instance | BindingFlags.NonPublic);
                        if (mTextField != null)
                            text = mTextField.GetValue(entry) as string;
                    }
                }

                return new ImguiSnapshotEntry
                {
                    Rect = rect,
                    StyleName = styleName ?? "unknown",
                    InferredType = InferControlType(styleName),
                    Text = text,
                    GroupName = groupName ?? "root",
                    Depth = depth,
                };
            }
            catch (Exception ex)
            {
                FlowStepDiagnostics.Capture().Exception(new InvalidOperationException("[UPilot Flow] IMGUI layout entry extraction failed.", ex));
                return null;
            }
        }

        private static string InferControlType(string styleName)
        {
            if (string.IsNullOrEmpty(styleName))
                return "unknown";

            string s = styleName.ToLowerInvariant();

            if (s.Contains("button")) return "button";
            if (s.Contains("textfield") || s.Contains("text field")) return "textfield";
            if (s.Contains("toggle")) return "toggle";
            if (s.Contains("label")) return "label";
            if (s.Contains("popup") || s.Contains("dropdown") || s.Contains("pulldown")) return "dropdown";
            if (s.Contains("toolbar")) return "toolbar";
            if (s.Contains("slider") || s.Contains("minmaxslider")) return "slider";
            if (s.Contains("scrollview") || s.Contains("scrollview")) return "scroller";
            if (s.Contains("box") || s.Contains("group")) return "group";
            if (s.Contains("foldout")) return "foldout";

            return "unknown";
        }

        private static bool InitializeReflection()
        {
            try
            {
                _guiLayoutUtilityType = typeof(GUILayoutUtility);
                _guiLayoutUtilityCurrentField = _guiLayoutUtilityType.GetField("current", NonPublicStatic);

                if (_guiLayoutUtilityCurrentField == null)
                {
                    FlowStepDiagnostics.Capture().Warning("[UPilot Flow] GUILayoutUtility.current field not found via reflection. IMGUI automation unavailable.");
                    return false;
                }

                // Determine GUILayoutGroup and GUILayoutEntry types from the same assembly
                var guiLayoutUtilityAssembly = _guiLayoutUtilityType.Assembly;
                _guiLayoutGroupType = guiLayoutUtilityAssembly.GetType("UnityEngine.GUILayoutGroup");
                _guiLayoutEntryType = guiLayoutUtilityAssembly.GetType("UnityEngine.GUILayoutEntry");

                if (_guiLayoutGroupType == null || _guiLayoutEntryType == null)
                {
                    FlowStepDiagnostics.Capture().Warning("[UPilot Flow] GUILayoutGroup or GUILayoutEntry type not found. IMGUI automation unavailable.");
                    return false;
                }

                _guiLayoutGroupEntriesField = _guiLayoutGroupType.GetField("entries", NonPublicInstance);
                _guiLayoutEntryRectField = _guiLayoutEntryType.GetField("rect", NonPublicInstance);
                _guiLayoutEntryStyleField = _guiLayoutEntryType.GetField("style", NonPublicInstance);
                _guiLayoutEntryTextField = _guiLayoutEntryType.GetField("text", NonPublicInstance);
                _guiLayoutGroupNameField = _guiLayoutGroupType.GetField("name", NonPublicInstance);

                _reflectionInitialized = true;
                return true;
            }
            catch (Exception ex)
            {
                FlowStepDiagnostics.Capture().Exception(new InvalidOperationException("[UPilot Flow] IMGUI reflection initialization failed.", ex));
                return false;
            }
        }
    }
}
