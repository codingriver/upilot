using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Reserved Case checkpoint entry, committed by the existing owner with the phase.
    /// Uses the existing shared JSON extension point; no checkpoint-format change or new writer.</summary>
    internal sealed class FlowFocusBudgetLedger
    {
        internal const string SharedKey = "__upilot_focus_budgets_v1";
        private readonly Dictionary<string, FlowFocusBudgetState> _states = new(StringComparer.Ordinal);
        internal bool Changed { get; private set; }
        internal FlowFocusBudgetLedger(string sharedJson)
        {
            var root = FlowJsonCodec.ParseObject(sharedJson);
            var entries = FlowJsonSchema.Property(root, SharedKey);
            if (entries == null) return;
            FlowJsonCodec.RequireType(entries, "array");
            foreach (var item in entries.Elements()) {
                FlowJsonCodec.RequireType(item, "object");
                if (item.Elements().Count() != 3) throw new FormatException("FLOW_FOCUS_BUDGET_INVALID");
                string key = FlowJsonCodec.RequiredString(item, "targetKey");
                var initial = FlowJsonSchema.Property(item, "initialAttempted");
                var count = FlowJsonSchema.Property(item, "recoveryAttempts");
                FlowJsonCodec.RequireType(initial, "boolean"); FlowJsonCodec.RequireType(count, "number");
                if (!int.TryParse(count.Value, out var recoveries) || recoveries < 0 || recoveries > 3
                    || _states.Count >= 256 || _states.ContainsKey(key)) throw new FormatException("FLOW_FOCUS_BUDGET_INVALID");
                _states.Add(key, new FlowFocusBudgetState { targetKey = key, initialAttempted = initial.Value == "true", recoveryAttempts = recoveries });
            }
        }
        internal FlowFocusBudgetState ForTarget(string key)
        {
            if (!_states.TryGetValue(key, out var value)) {
                if (_states.Count >= 256) throw new InvalidOperationException("FLOW_FOCUS_TARGET_LIMIT_EXCEEDED");
                _states.Add(key, value = new FlowFocusBudgetState { targetKey = key });
            }
            Changed = true; return value;
        }
        internal string Merge(string sharedJson)
        {
            var entries = new XElement("root", new XAttribute("type", "array"));
            foreach (var state in _states.Values.OrderBy(item => item.targetKey, StringComparer.Ordinal))
                entries.Add(new XElement("item", new XAttribute("type", "object"),
                    new XElement("targetKey", new XAttribute("type", "string"), state.targetKey),
                    new XElement("initialAttempted", new XAttribute("type", "boolean"), state.initialAttempted ? "true" : "false"),
                    new XElement("recoveryAttempts", new XAttribute("type", "number"), state.recoveryAttempts)));
            var root = FlowJsonCodec.ParseObject(sharedJson);
            FlowJsonCodec.SetProperty(root, SharedKey, entries); return FlowCanonicalJson.Write(root);
        }
    }
}
