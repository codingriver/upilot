using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Caller-driven, single-owner sample history. No clock, subscription, Unity callback or thread is installed.</summary>
    public sealed class FlowSampleWindow<T>
    {
        public readonly struct Sample
        {
            public readonly double Time;
            public readonly long? FrameId;
            public readonly T Value;
            internal Sample(double time, long? frameId, T value) { Time = time; FrameId = frameId; Value = value; }
        }
        private readonly Sample[] _ring;
        private int _start;
        private long? _lastFrame;
        public int Count { get; private set; }
        public long Total { get; private set; }
        public long Dropped => Total - Count;
        public Sample? First { get; private set; }
        public Sample? Last { get; private set; }
        public FlowSampleWindow(int capacity)
        {
            if (capacity < 1 || capacity > 65536) throw new ArgumentOutOfRangeException(nameof(capacity));
            _ring = new Sample[capacity];
        }
        /// <summary>Every call counts, including events with identical timestamps and values.</summary>
        public void RecordEvent(double time, T value) => Append(new Sample(time, null, value));
        /// <summary>Use one monotonically increasing frame identity stream per window. Old/duplicate frames do not count.</summary>
        public bool TryRecordFrame(long frameId, double time, T value)
        {
            if (_lastFrame.HasValue && frameId <= _lastFrame.Value) return false;
            Append(new Sample(time, frameId, value)); _lastFrame = frameId; return true;
        }
        private void Append(Sample sample)
        {
            if (double.IsInfinity(sample.Time) || double.IsNaN(sample.Time)) throw new ArgumentOutOfRangeException(nameof(sample.Time));
            Total = checked(Total + 1); First ??= sample; Last = sample;
            _ring[(_start + Count) % _ring.Length] = sample;
            if (Count < _ring.Length) Count++; else _start = (_start + 1) % _ring.Length;
        }
        /// <summary>Returns an ordered copy of the retained samples; reference-type values are not deep cloned.</summary>
        public Sample[] Snapshot()
        {
            var result = new Sample[Count];
            for (int i = 0; i < result.Length; i++) result[i] = _ring[(_start + i) % _ring.Length];
            return result;
        }
    }
}
