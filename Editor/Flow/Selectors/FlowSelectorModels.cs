using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Selector combinator type.
    /// </summary>
    public enum SelectorCombinator
    {
        Self,
        Descendant,
        Child,
    }

    /// <summary>
    /// Selector token type.
    /// </summary>
    public enum SelectorTokenType
    {
        Id,
        Class,
        Type,
        Attribute,
        Pseudo,
    }

    /// <summary>
    /// Compiled selector expression.
    /// </summary>
    [Serializable]
    public sealed class SelectorExpression
    {
        public string Raw;
        public List<SelectorSegment> Segments = new List<SelectorSegment>();
    }

    /// <summary>
    /// One selector segment token.
    /// </summary>
    [Serializable]
    public sealed class SelectorSegment
    {
        public SelectorCombinator Combinator = SelectorCombinator.Self;
        public SelectorTokenType TokenType;
        public string TokenValue;
        public string PseudoArguments;
    }

    /// <summary>
    /// Parsed selector for an IMGUI control.
    /// </summary>
    [Serializable]
    public sealed class ImguiSelector
    {
        public string Type;           // button, textfield, toggle, label, dropdown, toolbar, slider, scroller, group
        public string Text;           // text match (exact or partial)
        public int Index = -1;        // index match, -1 means unused
        public string Group;          // parent GUILayout group name
        public string ControlName;    // GUI.SetNextControlName value
        public bool Focused;          // match currently focused control
    }

}
