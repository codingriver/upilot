using System;
using System.Collections.Generic;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Locates IMGUI controls from a captured snapshot.
    /// </summary>
    public static class ImguiElementLocator
    {
        /// <summary>
        /// Finds the first entry matching the selector from the most recent snapshot.
        /// Returns null if not found.
        /// </summary>
        public static ImguiSnapshotEntry Find(ImguiSnapshot snapshot, ImguiSelector selector)
        {
            if (snapshot == null || snapshot.Entries == null || snapshot.Entries.Count == 0)
                return null;

            if (selector.Focused)
            {
                return FindFocused(snapshot);
            }

            var candidates = new List<ImguiSnapshotEntry>();
            foreach (var entry in snapshot.Entries)
            {
                if (MatchesType(entry, selector.Type) &&
                    MatchesText(entry, selector.Text) &&
                    MatchesGroup(entry, selector.Group) &&
                    MatchesControlName(entry, selector.ControlName))
                {
                    candidates.Add(entry);
                }
            }

            if (candidates.Count == 0)
                return null;

            if (selector.Index >= 0 && selector.Index < candidates.Count)
                return candidates[selector.Index];

            return candidates[0];
        }

        /// <summary>
        /// Finds all entries matching the selector.
        /// </summary>
        public static List<ImguiSnapshotEntry> FindAll(ImguiSnapshot snapshot, ImguiSelector selector)
        {
            var results = new List<ImguiSnapshotEntry>();
            if (snapshot == null || snapshot.Entries == null)
                return results;

            foreach (var entry in snapshot.Entries)
            {
                if (MatchesType(entry, selector.Type) &&
                    MatchesText(entry, selector.Text) &&
                    MatchesGroup(entry, selector.Group) &&
                    MatchesControlName(entry, selector.ControlName))
                {
                    results.Add(entry);
                }
            }
            return results;
        }

        private static ImguiSnapshotEntry FindFocused(ImguiSnapshot snapshot)
        {
            int focusedControl = GUIUtility.keyboardControl;
            if (focusedControl <= 0)
                return null;

            // IMGUI does not expose a direct control-id-to-rect mapping publicly.
            // Best-effort: return the entry whose rect contains the current mouse position
            // if the focused control is a known interactive element.
            // This is a heuristic fallback.
            Vector2 mouse = Event.current?.mousePosition ?? GUIUtility.GUIToScreenPoint(Event.current?.mousePosition ?? Vector2.zero);
            foreach (var entry in snapshot.Entries)
            {
                if (entry.Rect.Contains(mouse) &&
                    (entry.InferredType == "textfield" ||
                     entry.InferredType == "button" ||
                     entry.InferredType == "toggle" ||
                     entry.InferredType == "dropdown"))
                {
                    return entry;
                }
            }
            return null;
        }

        private static bool MatchesType(ImguiSnapshotEntry entry, string type)
        {
            if (string.IsNullOrEmpty(type))
                return true;
            return string.Equals(entry.InferredType, type, StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesText(ImguiSnapshotEntry entry, string text)
        {
            if (string.IsNullOrEmpty(text))
                return true;
            if (string.IsNullOrEmpty(entry.Text))
                return false;
            return entry.Text.IndexOf(text, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool MatchesGroup(ImguiSnapshotEntry entry, string group)
        {
            if (string.IsNullOrEmpty(group))
                return true;
            if (string.IsNullOrEmpty(entry.GroupName))
                return false;
            return entry.GroupName.IndexOf(group, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool MatchesControlName(ImguiSnapshotEntry entry, string controlName)
        {
            if (string.IsNullOrEmpty(controlName))
                return true;
            // ControlName is not stored in GUILayoutEntry. This requires instrumentation.
            // Returning true here allows instrumentation to filter separately.
            return true;
        }
    }
}
