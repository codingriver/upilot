using System;

namespace CodingRiver.UPilot.Flow
{
    // Independent of service initialization, registry discovery and executor state.
    internal static class FlowStepCapabilities
    {
        internal static FlowStepCapabilitiesPayload Describe() => new();
    }
}
