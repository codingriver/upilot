using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace CodingRiver.UPilot.Flow
{
    // One execution-local boundary. The real UPilot service lifetime remains untouched.
    internal sealed class FlowResetScope
    {
        private readonly HashSet<string> _pending = new(StringComparer.Ordinal);
        private readonly Action<string> _persist;
        private readonly Action<string, string[]> _persistPending;
        private string _generation;
        internal string ServiceLifetime { get; }
        internal string Generation => Volatile.Read(ref _generation);
        internal int PendingCount => _pending.Count;
        internal string[] PendingIds => _pending.OrderBy(id => id, StringComparer.Ordinal).ToArray();
        internal FlowResetScope(string lifetime, string generation, Action<string> persist,
            string[] pending = null, Action<string, string[]> persistPending = null)
        {
            if (string.IsNullOrEmpty(lifetime)) throw new InvalidOperationException("FLOW_SERVICE_LIFETIME_REQUIRED");
            if (generation != "0" && !Guid.TryParseExact(generation, "N", out _))
                throw new InvalidOperationException("FLOW_RESET_GENERATION_INVALID");
            ServiceLifetime = lifetime; _generation = generation; _persist = persist; _persistPending = persistPending;
            foreach (string id in pending ?? Array.Empty<string>()) if (!string.IsNullOrEmpty(id)) _pending.Add(id);
        }
        internal void RequireCurrent(string generation)
        {
            if (!string.Equals(generation, Generation, StringComparison.Ordinal))
                throw new OperationCanceledException("FLOW_HARD_RESET");
        }
        internal string Begin(string id, string expectedGeneration)
        {
            RequireCurrent(expectedGeneration);
            if (string.IsNullOrWhiteSpace(id) || id.IndexOfAny(new[] { '\r', '\n' }) >= 0) throw new ArgumentException("FLOW_START_INTENT_ID_REQUIRED");
            if (!_pending.Contains(id))
            {
                _persistPending?.Invoke(Generation, _pending.Concat(new[] { id }).ToArray());
                _pending.Add(id);
            }
            return Generation;
        }
        internal void End(string id, string expectedGeneration)
        {
            if (expectedGeneration != Generation || !_pending.Contains(id ?? "")) return;
            _persistPending?.Invoke(Generation, _pending.Where(item => item != id).ToArray());
            _pending.Remove(id);
        }
        internal void Reset()
        {
            string next = Guid.NewGuid().ToString("N");
            // Persist before revoking the old owner, so Domain Reload cannot recover it.
            _persist(next);
            Volatile.Write(ref _generation, next);
            _pending.Clear();
        }
    }
}
