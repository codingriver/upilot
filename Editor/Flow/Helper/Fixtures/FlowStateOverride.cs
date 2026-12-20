// SPDX-License-Identifier: MIT
using System;
using System.Runtime.CompilerServices;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Opaque identity for a live reference. Replacement and Domain Reload always produce a different token.</summary>
    public static class FlowFixtureIdentity
    {
        private sealed class Token { internal readonly string Value = Guid.NewGuid().ToString("N"); }
        private static readonly ConditionalWeakTable<object, Token> Tokens = new ConditionalWeakTable<object, Token>();
        public static string Of(object target)
        {
            if (target == null || target.GetType().IsValueType || target is UnityEngine.Object obj && obj == null)
                throw new ArgumentException("An existing reference target is required.", nameof(target));
            return Tokens.GetValue(target, _ => new Token()).Value;
        }
        /// <summary>For a receipt shared between Steps in the same Case only.</summary>
        public static string ForCase(FlowCaseContext owner) => owner == null ? throw new ArgumentNullException(nameof(owner)) : owner.RunId + "/" + owner.ActivationId;
    }

    /// <summary>A frozen, serializable compare-and-restore receipt. CLR null means absent; FlowJsonValue.Null means present null.</summary>
    public sealed class FlowStateOverride
    {
        public string Owner { get; }
        public string Target { get; }
        public FlowJsonValue Before { get; }
        public FlowJsonValue Applied { get; }
        private FlowStateOverride(string owner, string target, FlowJsonValue before, FlowJsonValue applied)
        {
            if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(target)) throw new ArgumentException("Owner and target identities are required.");
            Owner = owner; Target = target; Before = before; Applied = applied;
        }
        /// <summary>Prepare without writing. For cross-Step use, commit Record to Case.State before the effect phase.</summary>
        public static FlowStateOverride Prepare(string owner, string target, FlowJsonValue before, FlowJsonValue applied) => new FlowStateOverride(owner, target, before, applied);
        private static FlowJsonValue Pack(FlowJsonValue value) => value == null ? FlowJsonValue.EmptyObject : FlowJsonValue.EmptyObject.With("value", value);
        private static FlowJsonValue Unpack(FlowJsonValue field)
        {
            if (field == null || field.Kind != "object" || field.Properties.Count != (field.Contains("value") ? 1 : 0)) throw new FormatException("Invalid fixture value envelope.");
            return field.Property("value");
        }
        public FlowJsonValue Record => FlowJsonValue.EmptyObject.With("version", FlowJsonValue.From(1L)).With("owner", FlowJsonValue.From(Owner))
            .With("target", FlowJsonValue.From(Target)).With("before", Pack(Before)).With("applied", Pack(Applied));
        public static FlowStateOverride FromRecord(FlowJsonValue record)
        {
            if (record == null || record.Kind != "object" || record.Properties.Count != 5 || record.Integer("version") != 1) throw new FormatException("Invalid fixture override receipt.");
            return Prepare(record.String("owner"), record.String("target"), Unpack(record.Property("before")), Unpack(record.Property("applied")));
        }
        /// <summary>Apply only at the original committed effect. Neither this API nor restoration retries an uncertain dispatch.</summary>
        public void Apply(string owner, string actualTarget, Func<FlowJsonValue> read, Action<FlowJsonValue> write) => Change(owner, actualTarget, Before, Applied, read, write);
        public void Restore(string owner, string actualTarget, Func<FlowJsonValue> read, Action<FlowJsonValue> write) => Change(owner, actualTarget, Applied, Before, read, write);
        private void Change(string owner, string actualTarget, FlowJsonValue from, FlowJsonValue to, Func<FlowJsonValue> read, Action<FlowJsonValue> write)
        {
            if (!string.Equals(Owner, owner, StringComparison.Ordinal) || !string.Equals(Target, actualTarget, StringComparison.Ordinal))
                throw new InvalidOperationException("Fixture override owner or target identity changed.");
            Exchange(from, to, read, write, Equal);
        }
        private static bool Equal(FlowJsonValue a, FlowJsonValue b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null || a.Kind != b.Kind) return false;
            if (a.Kind == "array") { if (a.Items.Count != b.Items.Count) return false; for (int i = 0; i < a.Items.Count; i++) if (!Equal(a.Items[i], b.Items[i])) return false; return true; }
            if (a.Kind == "object") { if (a.Properties.Count != b.Properties.Count) return false; foreach (var kv in a.Properties) if (!Equal(kv.Value, b.Property(kv.Key))) return false; return true; }
            return a.ToJson() == b.ToJson();
        }
        internal static void Exchange<T>(T from, T to, Func<T> read, Action<T> write, Func<T,T,bool> same)
        {
            if (read == null || write == null) throw new ArgumentNullException(read == null ? nameof(read) : nameof(write));
            var current = read();
            if (same(current, to)) return;
            if (!same(current, from)) throw new InvalidOperationException("Fixture override conflict: preserving the current value.");
            write(to);
            if (!same(read(), to)) throw new InvalidOperationException("Fixture override readback failed.");
        }
    }

    /// <summary>Typed, same-domain override. The explicit snapshot function must detach mutable values on both capture and write.</summary>
    public static class FlowStateOverride<T>
    {
        public static void Set(FlowFixtureScope scope, string label, Func<string> identify, Func<T> read, Action<T> write, T applied, Func<T,T> snapshot, Func<T,T,bool> same)
        {
            if (scope == null || identify == null || read == null || write == null || snapshot == null || same == null) throw new ArgumentNullException("scope/override adapter");
            scope.BeforeAcquire(); string identity = identify();
            if (string.IsNullOrWhiteSpace(identity)) throw new ArgumentException("A non-empty fixture target identity is required.");
            void Check() { if (identify() != identity) throw new InvalidOperationException("Fixture override target identity changed."); }
            T Read() { Check(); return read(); } void Write(T v) { Check(); write(snapshot(v)); }
            T before = snapshot(Read()), after = snapshot(applied);
            scope.Defer(label, () => FlowStateOverride.Exchange(after, before, Read, Write, same), () => same(Read(), before));
            FlowStateOverride.Exchange(before, after, Read, Write, same);
        }
    }
}
