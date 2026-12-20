// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot
{
    /// <summary>Base Flow ships with UPilot. Optional SDK requests are managed independently.</summary>
    public static class UPilotFeatureManager
    {
        public static bool IsFlowRequested => true;
        public static bool IsFlowCompiled => true;
        public static bool IsFlowEnabled => true;
        public static string FlowUnavailableReason => string.Empty;
    }
}
