// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Reversible, explicit Editor settings. No global Undo, focus, preference enumeration or disk snapshot.</summary>
    public static class FlowEditorState
    {
        public static void SetTool(FlowFixtureScope scope, Tool tool)
        {
            FlowPreviewScene.RequireEdit();
            FlowStateOverride<Tool>.Set(scope, "current tool", () => "Tools.current", () => Tools.current, v => Tools.current = v, tool, v => v, (a,b) => a == b);
        }
        private sealed class Selected
        {
            internal readonly Object[] Objects;
            internal readonly Object Active;
            internal Selected(Object[] objects, Object active)
            {
                if (objects == null) throw new ArgumentNullException(nameof(objects));
                Objects = (Object[])objects.Clone(); Active = active;
                Validate();
            }
            internal void Validate()
            {
                if (Objects.Any(x => x == null) || Objects.Distinct().Count() != Objects.Length ||
                    (Objects.Length == 0 ? !ReferenceEquals(Active, null) : Active == null || !Objects.Contains(Active)))
                    throw new InvalidOperationException("Missing, destroyed, duplicated or non-member selection identity.");
            }
            internal bool Same(Selected b) => Active == b.Active && Objects.Length == b.Objects.Length && new HashSet<Object>(Objects).SetEquals(b.Objects);
            internal void Write()
            {
                Validate();
                // Assign the complete collection once; active is the leading selection. Do not recover focus or clear user Undo.
                Selection.objects = Objects.Length == 0 ? Array.Empty<Object>() : new[] {Active}.Concat(Objects.Where(o => o != Active)).ToArray();
            }
        }
        public static void SetSelection(FlowFixtureScope scope, Object[] objects, Object active)
        {
            FlowPreviewScene.RequireEdit();
            FlowStateOverride<Selected>.Set(scope, "editor selection", () => "Selection", () => new Selected(Selection.objects, Selection.activeObject),
                v => v.Write(), new Selected(objects, active), v => new Selected(v.Objects, v.Active), (a,b) => a.Same(b));
        }
        private struct Pref<T> { internal bool Present; internal T Value; }
        private static void SetPref<T>(FlowFixtureScope scope, string key, T value, Func<string,T,T> get, Action<string,T> set, T fallbackA, T fallbackB)
        {
            FlowPreviewScene.RequireEdit();
            if (string.IsNullOrWhiteSpace(key)) throw new ArgumentException("An explicit EditorPrefs key is required.", nameof(key));
            var cmp = EqualityComparer<T>.Default;
            Pref<T> Read()
            {
                if (!EditorPrefs.HasKey(key)) return default;
                T v = get(key, fallbackA);
                if (cmp.Equals(v, fallbackA) && !cmp.Equals(v, get(key, fallbackB))) throw new InvalidOperationException("Existing EditorPrefs type does not match: " + key);
                return new Pref<T> { Present = true, Value = v };
            }
            FlowStateOverride<Pref<T>>.Set(scope, "EditorPrefs:" + key, () => key, Read,
                p => { if (p.Present) set(key, p.Value); else EditorPrefs.DeleteKey(key); },
                new Pref<T>{Present = true, Value = value}, p => p, (a,b) => a.Present == b.Present && (!a.Present || cmp.Equals(a.Value,b.Value)));
        }
        public static void SetPreference(FlowFixtureScope scope, string key, string value) => SetPref(scope, key, value ?? throw new ArgumentNullException(nameof(value)), EditorPrefs.GetString, EditorPrefs.SetString, "", "\u0001");
        public static void SetPreference(FlowFixtureScope scope, string key, int value) => SetPref(scope, key, value, EditorPrefs.GetInt, EditorPrefs.SetInt, int.MinValue, int.MaxValue);
        public static void SetPreference(FlowFixtureScope scope, string key, float value) => SetPref(scope, key, value, EditorPrefs.GetFloat, EditorPrefs.SetFloat, float.MinValue, float.MaxValue);
        public static void SetPreference(FlowFixtureScope scope, string key, bool value) => SetPref(scope, key, value, EditorPrefs.GetBool, EditorPrefs.SetBool, false, true);
    }
}
