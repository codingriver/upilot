// -----------------------------------------------------------------------
// upilot Editor — Legacy entry points for service control.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using UnityEngine;
using System;

namespace CodingRiver.UPilot
{
    public static class UPilotMenuItems
    {
        public static async void RestartBridge()
        {
            try
            {
                var restart = UPilotQuickStart.RestartAsync();
                if (!restart.IsCompleted) Logger.Log("Menu", "UPilot 正在硬重启…");
                Logger.Log("Menu", await restart);
            }
            catch (Exception ex)
            {
                Logger.ReportFailure("SYSTEM", "[UPilot] 菜单硬重启失败：" + ex.Message, ex);
            }
        }

        public static bool ValidateRestartBridge() => !UPilotQuickStart.IsManualRestartInProgress &&
            !UPilotServiceMaintenance.IsActive && !UPilotUpdateService.Instance.IsServiceStartBlocked;

    }
}
