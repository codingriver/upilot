// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;

namespace CodingRiver.UPilot
{
    // A fixed service-probe deadline. Wall-clock values are diagnostic metadata only.
    internal readonly struct MonotonicProbeBudget
    {
        private static readonly Func<long> SystemMonotonicClock = () => NowMilliseconds;
        private static readonly Func<long> SystemUtcClock = () => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private readonly Func<long> _monotonicClock;

        internal static long NowMilliseconds => (long)(Stopwatch.GetTimestamp() * (1000d / Stopwatch.Frequency));
        internal long DeadlineMs { get; }
        internal long DiagnosticDeadlineUtcMs { get; }

        private MonotonicProbeBudget(long deadlineMonoMs, Func<long> monotonicClock, long diagnosticDeadlineUtcMs)
        {
            DeadlineMs = deadlineMonoMs;
            _monotonicClock = monotonicClock;
            DiagnosticDeadlineUtcMs = diagnosticDeadlineUtcMs;
        }

        internal static MonotonicProbeBudget FromDeadline(long deadlineMonoMs,
            Func<long> monotonicClock = null, long diagnosticDeadlineUtcMs = 0) =>
            new MonotonicProbeBudget(deadlineMonoMs, monotonicClock ?? SystemMonotonicClock, diagnosticDeadlineUtcMs);

        // Legacy UTC boundaries are converted once. Every later decision uses the captured monotonic deadline.
        internal static MonotonicProbeBudget FromUtcDeadline(long deadlineUtcMs, int maximumMs,
            Func<long> utcClock = null, Func<long> monotonicClock = null)
        {
            RequireNonnegative(maximumMs);
            var clock = monotonicClock ?? SystemMonotonicClock;
            var now = clock();
            var utcNow = (utcClock ?? SystemUtcClock)();
            var remaining = deadlineUtcMs > 0 ? Math.Min(maximumMs, PositiveDifference(deadlineUtcMs, utcNow)) : maximumMs;
            return new MonotonicProbeBudget(AddMilliseconds(now, (int)remaining), clock, deadlineUtcMs);
        }

        internal long RemainingMs(long nowMonoMs) => PositiveDifference(DeadlineMs, nowMonoMs);

        internal int RemainingMilliseconds(int maximumMs = int.MaxValue)
        {
            RequireNonnegative(maximumMs);
            return (int)Math.Min(maximumMs, RemainingMs((_monotonicClock ?? SystemMonotonicClock)()));
        }

        internal MonotonicProbeBudget Cap(int maximumMs)
        {
            RequireNonnegative(maximumMs);
            var clock = _monotonicClock ?? SystemMonotonicClock;
            return new MonotonicProbeBudget(Math.Min(DeadlineMs, AddMilliseconds(clock(), maximumMs)),
                clock, DiagnosticDeadlineUtcMs);
        }

        internal void ThrowIfExpired(string message)
        {
            if (RemainingMilliseconds() == 0) throw new TimeoutException(message);
        }

        private static long PositiveDifference(long deadline, long now)
        {
            if (deadline <= now) return 0;
            if (now < 0 && deadline > long.MaxValue + now) return long.MaxValue;
            return deadline - now;
        }

        private static long AddMilliseconds(long start, int duration) =>
            start > long.MaxValue - duration ? long.MaxValue : start + duration;

        private static void RequireNonnegative(int maximumMs)
        {
            if (maximumMs < 0) throw new ArgumentOutOfRangeException(nameof(maximumMs));
        }
    }
}
