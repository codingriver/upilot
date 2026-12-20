// SPDX-License-Identifier: MIT
using System;
namespace CodingRiver.UPilot
{
    internal static class UPilotMonoHookLifecycleFilter
    {
        internal static bool Includes(Type type, UPilotTracerSettings settings, out string reason) =>
            Includes(type, settings, string.Empty, out reason);

        internal static bool Includes(Type type, UPilotTracerSettings settings, string pointId, out string reason)
        {
            if (type == null) { reason = "类型为空"; return false; }
            return UPilotTraceFilterEngine.IncludesLifecycleType(type, pointId,
                settings ?? UPilotTracerSettings.instance, out reason);
        }
    }
}
