using System;
using System.Diagnostics;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>UTC-shaped deadlines advanced by the process monotonic clock. Persist the origin across Domain Reload.</summary>
    public sealed class FlowDeadlineClock
    {
        public long OriginUtcMs { get; }
        public long OriginTimestamp { get; }
        public FlowDeadlineClock() : this(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Stopwatch.GetTimestamp()) { }
        public FlowDeadlineClock(long originUtcMs, long originTimestamp)
        { OriginUtcMs = originUtcMs; OriginTimestamp = originTimestamp; }
        public long Now() => At(Stopwatch.GetTimestamp());
        public long At(long timestamp) => checked(OriginUtcMs + (long)((timestamp - OriginTimestamp) * (1000d / Stopwatch.Frequency)));
    }

    /// <summary>Deadline observation without Step, fixture or native callback dispatch during an Editor transition.</summary>
    public interface IFlowDeadlineOwner
    {
        void ObserveDeadlines();
    }
}
