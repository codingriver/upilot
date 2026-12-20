using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    // Part of the normal explicit Sprite assignment, before verification/save. Unity initializes
    // SpriteRenderer size on its first Sprite assignment. Size stays unchanged; an explicitly
    // previewed false -> true initialization flag is the only permitted derived field change.
    // No catch/finally restoration: an assignment failure stops the operation without further effects.
    internal sealed class SpriteAssignmentFields
    {
        private readonly SpriteRenderer renderer;
        private readonly Vector2 size;
        private readonly bool? wasAssigned;
        private readonly bool initializes;
        internal const string InitializationEffect = "engine_state: m_WasSpriteAssigned=false->true; m_Size preserved";
        private SpriteAssignmentFields(SpriteRenderer renderer, bool initializes)
        {
            this.renderer = renderer;
            this.initializes = initializes;
            var serialized = new SerializedObject(renderer);
            size = serialized.FindProperty("m_Size").vector2Value;
            var initialized = serialized.FindProperty("m_WasSpriteAssigned");
            if (initialized != null) wasAssigned = initialized.boolValue;
            if (initializes && wasAssigned != false) throw new InvalidOperationException("baseline_changed: SpriteRenderer initialization state");
        }
        internal static bool WillInitialize(UnityEngine.Object value, string field, object target)
        {
            if (!(value is SpriteRenderer) || field != "m_Sprite" || !(target is Sprite sprite) || sprite == null) return false;
            var initialized = new SerializedObject(value).FindProperty("m_WasSpriteAssigned");
            return initialized != null && !initialized.boolValue;
        }
        internal static SpriteAssignmentFields Capture(UnityEngine.Object value, string field, bool initializes = false) => Capture(value, new[] { field }, initializes);
        internal static SpriteAssignmentFields Capture(UnityEngine.Object value, IEnumerable<string> fields, bool initializes = false) =>
            value is SpriteRenderer renderer && fields.Contains("m_Sprite", StringComparer.Ordinal) ? new SpriteAssignmentFields(renderer, initializes) : null;
        internal static void IncludeInitialization(Dictionary<string, string> expected, string objectId)
        {
            if (!expected.TryGetValue(objectId, out string fingerprint)) throw new InvalidOperationException("initialization_expectation_object_missing: " + objectId);
            var lines = fingerprint.Split('\n'); int matched = 0;
            for (int index = 0; index < lines.Length; index++)
            {
                if (lines[index] == "m_WasSpriteAssigned=false") { lines[index] = "m_WasSpriteAssigned=true"; matched++; }
                else if (lines[index] == "m_WasSpriteAssigned=Boolean:false") { lines[index] = "m_WasSpriteAssigned=Boolean:true"; matched++; }
            }
            if (matched != 1) throw new InvalidOperationException("baseline_changed: exact SpriteRenderer initialization expectation missing " + objectId);
            expected[objectId] = string.Join("\n", lines);
        }
        internal void CompleteAssignment()
        {
            if (renderer.size != size) renderer.size = size;
            var initialized = new SerializedObject(renderer).FindProperty("m_WasSpriteAssigned");
            if (wasAssigned.HasValue && (initialized == null || initialized.boolValue != (initializes || wasAssigned.Value)))
                throw new InvalidOperationException("verification_failed: SpriteRenderer initialization state");
            if (initializes && renderer.sprite == null) throw new InvalidOperationException("verification_failed: initialized SpriteRenderer has no Sprite");
        }
    }
}
