// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using Process = System.Diagnostics.Process;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class EditorWindowPixelCapture
    {
        public string imageData;
        public int width;
        public int height;
        public string captureApi;
        public long windowHandle;
        public int unityProcessId;
        public int windowLeft;
        public int windowTop;
        public int windowRight;
        public int windowBottom;
        public bool foreground;
        public bool occlusionSensitive;
        public bool pixelSourceVerified;
        public bool degraded;
        public string degradeReason;
        public long repaintRequestedAtUtcMs;
        public long capturedAtUtcMs;
        public string originalError;
        public ulong instanceId;
        public float pixelsPerPoint;
        public string mappingEvidence;
        public int contentLeft;
        public int contentTop;
        public int contentRight;
        public int contentBottom;
        public int cropLeft;
        public int cropTop;
        public int cropRight;
        public int cropBottom;
        public bool contentRectVerified;
        public bool cropComplete;
        public bool includesDecorations;
        public string geometrySource;
    }

    public sealed class EditorWindowCaptureException : InvalidOperationException
    {
        public readonly EditorWindowPixelCapture Diagnostics;
        public EditorWindowCaptureException(string message, EditorWindowPixelCapture diagnostics) : base(message)
        {
            Diagnostics = diagnostics;
        }
    }

    /// <summary>
    /// 全窗口级布局诊断：每一区域的宽度、内容最大宽度、横向溢出检测；
    /// 供 MCP resource / tool 读取，用于自动化验收。
    /// </summary>
    [InitializeOnLoad]
    public static class UPilotWindowDiagnostics
    {
        // Window diagnostics are a projection of the capture core's target identity/geometry.
        public static int DomainReloadEpoch => FastCaptureWindows.DomainReloadEpoch;
        internal static Func<EditorWindow, bool> RejectNativeCaptureForTesting
        { get => FastCaptureWindows.RejectNativeCaptureForTesting; set => FastCaptureWindows.RejectNativeCaptureForTesting = value; }
        internal static Action<EditorWindow> AfterNativeCaptureForTesting
        { get => FastCaptureWindows.AfterNativeCaptureForTesting; set => FastCaptureWindows.AfterNativeCaptureForTesting = value; }
        internal static UnityEngine.Object ResolveNativeTooltip(string instanceId, string domain) => FastCaptureWindows.ResolveNativeTooltip(instanceId, domain);
        internal static IEnumerable<EditorWindowInfo> ListNativeTooltips() => FastCaptureWindows.ListNativeTooltips().Select(w => new EditorWindowInfo {
            instanceId = w.instanceId, domainGeneration = w.domainGeneration, typeName = w.typeName, fullTypeName = w.fullTypeName,
            title = w.title, nativeTooltip = w.nativeTooltip, windowHandle = w.windowHandle, posX = w.posX, posY = w.posY, width = w.width, height = w.height });
        public static bool TryGetEditorWindowMinimized(EditorWindow window, out bool minimized, out long windowHandle) => FastCaptureWindows.TryGetEditorWindowMinimized(window, out minimized, out windowHandle);
        public static bool TryGetUnityEditorMinimized(out bool minimized, out long windowHandle) => FastCaptureWindows.TryGetUnityEditorMinimized(out minimized, out windowHandle);
        public static bool TryGetFocusedWindowHandle(EditorWindow window, out IntPtr handle, out string evidence) => FastCaptureWindows.TryGetFocusedWindowHandle(window, out handle, out evidence);
        public static bool TryGetMappedWindowHandle(EditorWindow window, bool requireExclusive, out IntPtr handle, out string evidence) => FastCaptureWindows.TryGetMappedWindowHandle(window, requireExclusive, out handle, out evidence);
#if UNITY_EDITOR_WIN
        internal enum FocusHostFailure { Unverified, NoActiveHwnd }
        internal static bool ObserveFocusedHost(EditorWindow window, out IntPtr handle, out string evidence, out object container, out FocusHostFailure failure)
        { bool result = FastCaptureWindows.ObserveFocusedHost(window, out handle, out evidence, out container, out var nativeFailure); failure = (FocusHostFailure)nativeFailure; return result; }
        internal static bool TryResolveExclusiveFocusHost(EditorWindow window, object originalContainer, out IntPtr handle, out string evidence) => FastCaptureWindows.TryResolveExclusiveFocusHost(window, originalContainer, out handle, out evidence);
#endif
        // ── Per-section snapshots ────────────────────────────────────────────

        public static float  WindowWidth;
        public static float  WindowHeight;
        public static int    ActiveTab;
        public static long   UpdatedUnixMs;
        public static bool   WindowOpen;

        public static readonly Dictionary<string, SectionSnapshot> Sections = new();

        public struct SectionSnapshot
        {
            public float DesiredWidth;
            public float AllocatedWidth;
            public bool  OverflowRisk;
        }

        public static void RecordWindow(float w, float h, int tab)
        {
            WindowWidth   = w;
            WindowHeight  = h;
            ActiveTab     = tab;
            WindowOpen    = true;
            UpdatedUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        public static void RecordSection(string name, float desiredW, float allocatedW)
        {
            Sections[name] = new SectionSnapshot
            {
                DesiredWidth  = desiredW,
                AllocatedWidth = allocatedW,
                OverflowRisk  = desiredW > allocatedW + 1f,
            };
        }

        public static void OnWindowClosed()
        {
            WindowOpen = false;
            Sections.Clear();
        }

        // ── Health score ─────────────────────────────────────────────────────

        public static string ComputeHealthScore()
        {
            if (!WindowOpen) return "unknown";
            foreach (var kv in Sections)
            {
                if (kv.Value.OverflowRisk) return "fail";
            }
            return "ok";
        }

        // ── Code version (assembly) ──────────────────────────────────────────

        private static string _cachedCodeVersion;

        private static string ProjectSessionKey(string key)
        {
            return UPilotPreferences.ProjectKey(key);
        }

        public static string CodeVersion
        {
            get
            {
                if (_cachedCodeVersion != null) return _cachedCodeVersion;
                var asm = typeof(UPilotWindowDiagnostics).Assembly;
                var name = asm.GetName();
                _cachedCodeVersion = $"{name.Name}@{name.Version}";
                return _cachedCodeVersion;
            }
        }

    }
}
