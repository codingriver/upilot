using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>仅聚合诊断，不持有执行权限、计时器或持久化生命周期。</summary>
    public sealed class FlowPerformanceLedger
    {
        // Bounded active-Case detail; completed Cases are rolled into Suite totals after export.
        public bool Enabled { get; }
        public FlowPerformanceLedger(bool enabled = true)
        {
            Enabled = enabled;
            if (enabled) { _samples = new Dictionary<string, FlowPerformanceSample>(); _segment = Guid.NewGuid().ToString("N"); }
        }
        internal long Timestamp() => Enabled ? Stopwatch.GetTimestamp() : 0;
        public const int Capacity = 8192;
        private readonly object _gate = new object();
        private readonly Dictionary<string, FlowPerformanceSample> _samples;
        private readonly string _segment;
        private long _dropped;
        private bool _resumed;
        /// <summary>计量一个真实调用区间；嵌套区间保留在 span 维度，不能累加为墙钟总时间。</summary>
        public IDisposable Measure(string name, string runId = null, string instanceId = null)
            => Enabled ? new Measurement(this, name, runId, instanceId) : null;
        private sealed class Measurement : IDisposable
        {
            private FlowPerformanceLedger _owner;
            private readonly string _name, _run, _instance;
            private readonly long _started = Stopwatch.GetTimestamp();
            internal Measurement(FlowPerformanceLedger owner, string name, string run, string instance)
            { _owner = owner; _name = name; _run = run; _instance = instance; }
            public void Dispose()
            {
                var owner = System.Threading.Interlocked.Exchange(ref _owner, null);
                owner?.Add("span", _name, _run, _instance, Stopwatch.GetTimestamp() - _started);
            }
        }
        public void MarkResumed() { lock (_gate) _resumed = true; }
        /// <summary>After durable Case export, retain totals without carrying occurrence history into later Cases.</summary>
        public void RollUpCase(string runId)
        {
            if (!Enabled || string.IsNullOrEmpty(runId)) return;
            lock (_gate)
            {
                var completed = _samples.Where(pair => pair.Value.runId == runId).ToArray();
                foreach (var pair in completed) _samples.Remove(pair.Key);
                foreach (var pair in completed)
                {
                    var sample = pair.Value;
                    string key = sample.dimension + "\n" + sample.name + "\n\n";
                    if (!_samples.TryGetValue(key, out var aggregate))
                    {
                        aggregate = new FlowPerformanceSample { dimension = sample.dimension, name = sample.name };
                        _samples.Add(key, aggregate);
                    }
                    aggregate.count += sample.count; aggregate.totalMs += sample.totalMs;
                    aggregate.maxMs = Math.Max(aggregate.maxMs, sample.maxMs); aggregate.bytes += sample.bytes;
                }
            }
        }
        public void Add(string dimension, string name, string runId, string instanceId, long ticks, long bytes = 0)
        {
            if (!Enabled || ticks < 0) return;
            string key = dimension + "\n" + name + "\n" + runId + "\n" + instanceId;
            lock (_gate)
            {
                if (!_samples.TryGetValue(key, out var item))
                {
                    if (_samples.Count >= Capacity) { _dropped++; return; }
                    item = new FlowPerformanceSample { dimension = dimension, name = name, runId = runId, instanceId = instanceId };
                    _samples.Add(key, item);
                }
                double ms = ticks * (1000d / Stopwatch.Frequency);
                item.count++; item.totalMs += ms; item.maxMs = Math.Max(item.maxMs, ms); item.bytes += bytes;
            }
        }
        /// <summary>按原到期点分割一个单调时钟区间；phase 与 reason 各自覆盖区间，不能跨维度相加。</summary>
        public void AddObservedInterval(string phase, string reason, string runId, string instanceId,
            long start, long end, long pollDue = 0)
        {
            if (end <= start) return;
            Add("phase", phase, runId, instanceId, end - start);
            if (reason == "pollWait" && pollDue > 0)
            {
                long split = Math.Max(start, Math.Min(end, pollDue));
                if (split > start) Add("reason", "pollWait", runId, instanceId, split - start);
                if (end > split) Add("reason", "pollDispatchLate", runId, instanceId, end - split);
            }
            else Add("reason", reason, runId, instanceId, end - start);
        }
        public FlowPerformanceSnapshot Snapshot(string boundary, bool terminal = false, string runId = null, string instanceId = null)
        {
            if (!Enabled) return null;
            lock (_gate)
                return new FlowPerformanceSnapshot {
                    segmentId = _segment, boundary = boundary, terminal = terminal, resumed = _resumed, droppedSamples = _dropped,
                    samples = _samples.Values.Where(x => (runId == null || (x.runId ?? "") == runId)
                        && (instanceId == null || (x.instanceId ?? "") == instanceId))
                        .Select(x => new FlowPerformanceSample { dimension = x.dimension, name = x.name,
                            runId = x.runId, instanceId = x.instanceId, count = x.count, bytes = x.bytes,
                            totalMs = x.totalMs, maxMs = x.maxMs }).ToArray()
                };
        }
    }
}
