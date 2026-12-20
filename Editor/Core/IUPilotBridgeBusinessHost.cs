// SPDX-License-Identifier: MIT
using System;
using UnityEditor;

namespace CodingRiver.UPilot
{
    // Business routes and observers are optional; core compile facts belong to the Bridge.
    internal interface IUPilotBridgeBusinessHost
    {
        UPilotPlayInputService PlayInputService { get; }
        UPilotExecutionService ExecutionService { get; }
        UPilotReflectionService ReflectionService { get; }
        void RegisterCommands();
        void AttachLifecycle(UPilotMcpServerManager manager);
        string ResetActiveWork(string preservedRecoveryOwnerId = "");
        void OnPlayModeStateChanged(PlayModeStateChange change);
    }

    internal static class UPilotBridgeComposition
    {
        internal static IUPilotBridgeBusinessHost Create(UPilotBridge bridge, UPilotCompileService compileService,
            System.Func<IUPilotBridgeBusinessHost> createHost = null)
        {
            IUPilotBridgeBusinessHost host = null;
            TryObserve("construction", () => host = createHost != null
                ? createHost() : new UPilotBridgeBusinessHost(bridge, compileService, true));
            return host;
        }

        internal static bool TryObserve(string phase, System.Action observer, bool terminal = true)
        {
            try { observer(); return true; }
            catch (System.Exception ex)
            {
                Logger.ReportFailure("BRIDGE", "Business host " + phase + " failed", ex,
                    scope: "bridge-business|" + phase, terminal: terminal);
                return false;
            }
        }
    }
}
