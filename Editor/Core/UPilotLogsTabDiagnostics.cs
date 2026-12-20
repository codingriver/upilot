// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using UnityEngine;

namespace CodingRiver.UPilot
{
    /// <summary>
    /// 供 MCP resource 读取：维护区域通信日志滚动区的最近一次布局参数（主线程写入）。
    /// </summary>
    public static class UPilotLogsTabDiagnostics
    {
        public static bool   SnapshotValid;
        public static int    ActiveTab;
        public static float  WindowWidth;
        public static float  ScrollViewportWidth;
        public static float  LabelMaxWidth;
        public static float  ScrollX;
        public static float  ScrollY;
        public static long   UpdatedUnixMs;

        public static void RecordLogsTab(float winW, float viewportW, float labelW, Vector2 scroll)
        {
            SnapshotValid         = true;
            ActiveTab             = UPilotStatusWindow.MaintenanceTab;
            WindowWidth           = winW;
            ScrollViewportWidth   = viewportW;
            LabelMaxWidth         = labelW;
            ScrollX               = scroll.x;
            ScrollY               = scroll.y;
            UpdatedUnixMs         = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        public static void ClearNotOnLogsTab()
        {
            SnapshotValid = false;
            ActiveTab     = 0;
        }
    }
}
