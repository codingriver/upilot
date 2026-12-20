using System.Globalization;
using UnityEditor;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowExecutionService
    {
        private static readonly FlowDeadlineClock s_clock = CreateClock();
        internal static long ClockNow => s_clock.Now();
        private static FlowDeadlineClock CreateClock()
        {
            const string key = "UPilot.Flow.ClockOrigin";
            string[] origin = SessionState.GetString(key, "").Split(':');
            if (origin.Length == 2 && long.TryParse(origin[0], NumberStyles.None, CultureInfo.InvariantCulture, out long utc)
                && long.TryParse(origin[1], NumberStyles.None, CultureInfo.InvariantCulture, out long ticks))
                return new FlowDeadlineClock(utc, ticks);
            var clock = new FlowDeadlineClock();
            SessionState.SetString(key, clock.OriginUtcMs.ToString(CultureInfo.InvariantCulture) + ":"
                + clock.OriginTimestamp.ToString(CultureInfo.InvariantCulture));
            return clock;
        }
    }
}
