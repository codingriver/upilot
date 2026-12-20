using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// A single captured entry from a GUILayout layout batch.
    /// </summary>
    [Serializable]
    public sealed class ImguiSnapshotEntry
    {
        public Rect Rect;
        public string InferredType;   // button, textfield, toggle, label, dropdown, toolbar, slider, scroller, group, unknown
        public string Text;           // text content if available
        public string StyleName;      // GUIStyle.name
        public string GroupName;      // owning GUILayoutGroup identifier
        public int Depth;             // nesting depth in the layout tree
        public int GlobalIndex;       // index in the flattened snapshot list

        public override string ToString()
        {
            return $"[{GlobalIndex}] {InferredType} '{Text}' rect={Rect} style={StyleName} group={GroupName}";
        }
    }
}
