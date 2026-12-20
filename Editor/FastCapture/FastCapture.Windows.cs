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
    internal class NativeWindowInfo
    {
        public string windowHandle;
        public ulong instanceId;
        public string domainGeneration;
        public string typeName;
        public string fullTypeName;
        public string title;
        public float posX;
        public float posY;
        public float width;
        public float height;
        public bool hasFocus;
        public bool docked;
        public bool hasUIToolkit;
        public bool nativeTooltip;
    }
    [Serializable]
    internal sealed class NativeWindowPixels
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

    internal sealed class NativeWindowCaptureException : InvalidOperationException
    {
        public readonly NativeWindowPixels Diagnostics;
        public NativeWindowCaptureException(string message, NativeWindowPixels diagnostics) : base(message)
        {
            Diagnostics = diagnostics;
        }
    }

    /// <summary>
    /// 全窗口级布局诊断：每一区域的宽度、内容最大宽度、横向溢出检测；
    /// 供 MCP resource / tool 读取，用于自动化验收。
    /// </summary>
    [InitializeOnLoad]
    internal static class FastCaptureWindows
    {
        internal static Func<EditorWindow, bool> RejectNativeCaptureForTesting;
        internal static Action<EditorWindow> AfterNativeCaptureForTesting;
        internal static UnityEngine.Object ResolveNativeTooltip(string instanceId, string domain)
        {
            if (string.IsNullOrWhiteSpace(domain) || domain != DomainReloadEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidOperationException("TOOLTIP_DOMAIN_MISMATCH");
            if (!ulong.TryParse(instanceId, out var id) || id == 0)
                throw new InvalidOperationException("TOOLTIP_INSTANCE_ID_REQUIRED");
            var tooltip = FastCaptureObjectIds.ObjectFromWireId(id);
            if (tooltip == null || tooltip.GetType().FullName != "UnityEditor.TooltipView")
                throw new InvalidOperationException("TOOLTIP_NOT_FOUND_OR_WRONG_TYPE");
            return tooltip;
        }

        internal static IEnumerable<NativeWindowInfo> ListNativeTooltips()
        {
#if UNITY_EDITOR_WIN
            var type = typeof(EditorWindow).Assembly.GetType("UnityEditor.TooltipView");
            if (type == null) yield break;
            foreach (var tooltip in Resources.FindObjectsOfTypeAll(type))
            {
                if (!TryGetTooltipGeometry(tooltip, out var rect, out var scale, out _)) continue;
                var handle = FindMappedUnityView(tooltip, rect, out _);
                if (handle == IntPtr.Zero) continue;
                yield return new NativeWindowInfo {
                    instanceId = FastCaptureObjectIds.ToWireId(tooltip), domainGeneration = DomainReloadEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    typeName = "TooltipView", fullTypeName = type.FullName, title = "", nativeTooltip = true,
                    windowHandle = handle.ToInt64().ToString(), posX = rect.Left / scale, posY = rect.Top / scale,
                    width = (rect.Right - rect.Left) / scale, height = (rect.Bottom - rect.Top) / scale,
                };
            }
#else
            yield break;
#endif
        }

        internal static NativeWindowPixels CaptureNativeTooltip(UnityEngine.Object tooltip, string domain)
        {
#if UNITY_EDITOR_WIN
            var id = tooltip == null ? "" : FastCaptureObjectIds.ToWireId(tooltip).ToString();
            ResolveNativeTooltip(id, domain);
            if (!TryGetTooltipGeometry(tooltip, out var rect, out var scale, out var container))
                throw new InvalidOperationException("TOOLTIP_GEOMETRY_UNVERIFIED");
            var hwnd = FindMappedUnityView(tooltip, rect, out var mapping);
            if (hwnd == IntPtr.Zero) throw new InvalidOperationException("TOOLTIP_HOST_UNVERIFIED");
            if (!TryPrintWindowCrop(hwnd, rect, out var png, out var width, out var height,
                out var host, out _, out var crop, out var verified, out var error))
                throw new InvalidOperationException("TOOLTIP_CAPTURE_FAILED: " + error);
            if (!verified || tooltip == null || ResolveNativeTooltip(id, domain) != tooltip
                || !TryGetTooltipGeometry(tooltip, out var after, out var afterScale, out var afterContainer)
                || !SameRect(rect, after) || scale != afterScale || !ReferenceEquals(container, afterContainer)
                || FindMappedUnityView(tooltip, after, out _) != hwnd
                || !GetWindowRect(hwnd, out var afterHost) || !SameRect(host, afterHost))
                throw new InvalidOperationException("TOOLTIP_CHANGED_DURING_CAPTURE");
            return new NativeWindowPixels {
                imageData = Convert.ToBase64String(png), width = width, height = height,
                instanceId = FastCaptureObjectIds.ToWireId(tooltip), windowHandle = hwnd.ToInt64(),
                unityProcessId = Process.GetCurrentProcess().Id, pixelsPerPoint = scale,
                captureApi = "Win32.PrintWindow(PW_RENDERFULLCONTENT)", pixelSourceVerified = true,
                contentRectVerified = true, cropComplete = width == rect.Right - rect.Left && height == rect.Bottom - rect.Top,
                foreground = GetForegroundWindow() == hwnd, mappingEvidence = mapping,
                capturedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                geometrySource = "TooltipView.screenPosition+GUIView.GetBackingScaleFactor;Win32.clientContainment",
                windowLeft = host.Left, windowTop = host.Top, windowRight = host.Right, windowBottom = host.Bottom,
                contentLeft = rect.Left, contentTop = rect.Top, contentRight = rect.Right, contentBottom = rect.Bottom,
                cropLeft = crop.Left, cropTop = crop.Top, cropRight = crop.Right, cropBottom = crop.Bottom,
            };
#else
            throw new NotSupportedException("TOOLTIP_PLATFORM_UNSUPPORTED");
#endif
        }

#if UNITY_EDITOR_WIN
        private static bool TryGetTooltipGeometry(UnityEngine.Object tooltip, out NativeRect rect, out float scale, out object container)
        {
            rect = default; scale = 0; container = null;
            if (tooltip == null || tooltip.GetType().FullName != "UnityEditor.TooltipView") return false;
            container = ReadWindowMember(tooltip, "window");
            if (container == null || !(ReadWindowMember(tooltip, "screenPosition") is Rect bounds)) return false;
            var method = tooltip.GetType().GetMethod("GetBackingScaleFactor", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (method == null) return false;
            scale = Convert.ToSingle(method.Invoke(tooltip, null));
            if (scale <= 0 || float.IsNaN(scale) || float.IsInfinity(scale) || bounds.width <= 0 || bounds.height <= 0) return false;
            rect = new NativeRect { Left = Mathf.RoundToInt(bounds.x * scale), Top = Mathf.RoundToInt(bounds.y * scale),
                Right = Mathf.RoundToInt(bounds.xMax * scale), Bottom = Mathf.RoundToInt(bounds.yMax * scale) };
            return true;
        }
#endif

        private const string DomainReloadTsKey = "UPilot.DomainReloadTimestamp";

        static FastCaptureWindows()
        {
            SessionState.SetInt(ProjectSessionKey(DomainReloadTsKey), (int)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000));
        }

        public static int DomainReloadEpoch => SessionState.GetInt(ProjectSessionKey(DomainReloadTsKey), 0);

        private static string ProjectSessionKey(string key)
        {
            return key + ":" + Application.dataPath;
        }

        // ── Editor window screenshot (Windows) ──────────────────────────────

        public static NativeWindowPixels CaptureEditorWindowPixels(EditorWindow window, bool allowFallback = false) => CaptureEditorWindowPixels(window, allowFallback, null);
        internal static NativeWindowPixels CaptureEditorWindowPixels(EditorWindow window, bool allowFallback, Action checkOriginalOwner)
        {
            checkOriginalOwner?.Invoke();
#if UNITY_EDITOR_WIN
            return checkOriginalOwner == null ? CaptureEditorWindowWin(window, allowFallback)
                : FastCaptureNative.WithScope(checkOriginalOwner, () => CaptureEditorWindowWin(window, allowFallback, checkOriginalOwner));
#else
            return null;
#endif
        }

        public static bool TryGetEditorWindowMinimized(
            EditorWindow window,
            out bool minimized,
            out long windowHandle)
        {
            minimized = false;
            windowHandle = 0;
#if UNITY_EDITOR_WIN
            if (!TryGetMappedWindowHandleCore(window, false, true, out var hwnd, out _)) return false;
            windowHandle = hwnd.ToInt64();
            minimized = IsIconic(hwnd);
            return true;
#else
            return false;
#endif
        }

        public static bool TryGetUnityEditorMinimized(out bool minimized, out long windowHandle)
        {
            minimized = false;
            windowHandle = 0;
#if UNITY_EDITOR_WIN
            var hwnd = Process.GetCurrentProcess().MainWindowHandle;
            if (hwnd == IntPtr.Zero) return false;
            windowHandle = hwnd.ToInt64();
            minimized = IsIconic(hwnd);
            return true;
#else
            return false;
#endif
        }

        // A focused GUIView plus its thread's active native window disambiguates overlapping containers.
        // Unlike EditorWindow.position, GUIView.screenPosition is already in desktop coordinates.
        public static bool TryGetFocusedWindowHandle(EditorWindow window, out IntPtr handle, out string evidence)
        {
#if UNITY_EDITOR_WIN
            return ObserveFocusedHost(window, out handle, out evidence, out _, out _);
#else
            handle = IntPtr.Zero; evidence = "WINDOW_FOCUSED_MAPPING_UNAVAILABLE"; return false;
#endif
        }

#if UNITY_EDITOR_WIN
        internal enum FocusHostFailure { Unverified, NoActiveHwnd }

        internal static bool ObserveFocusedHost(EditorWindow window, out IntPtr handle, out string evidence,
            out object container, out FocusHostFailure failure)
        {
            handle = IntPtr.Zero; container = null; evidence = "WINDOW_FOCUSED_MAPPING_UNAVAILABLE";
            failure = FocusHostFailure.Unverified;
            if (window == null || EditorWindow.focusedWindow != window
                || !TryGetContentGeometry(window, out var target, out _, out var view, out container)) return false;
            var active = GetActiveWindow();
            if (active == IntPtr.Zero) { failure = FocusHostFailure.NoActiveHwnd; return false; }
            handle = FindMappedUnityView(view, target, out evidence, preferred: active);
            return handle != IntPtr.Zero && GetActiveWindow() == handle && EditorWindow.focusedWindow == window;
        }

        // Resolution only: use the target's current content geometry, not a remembered HWND or title.
        internal static bool TryResolveExclusiveFocusHost(EditorWindow window, object originalContainer,
            out IntPtr handle, out string evidence)
        {
            handle = IntPtr.Zero; evidence = "WINDOW_CONTAINER_CHANGED";
            if (window == null || originalContainer == null ||
                !TryGetContentGeometry(window, out var target, out _, out var view, out var container) ||
                !ReferenceEquals(container, originalContainer)) return false;
            if (!HasExclusiveContainer(window, container)) { evidence = "WINDOW_CONTAINER_NOT_EXCLUSIVE"; return false; }
            handle = FindMappedUnityView(view, target, out evidence);
            return handle != IntPtr.Zero;
        }
#endif

#if !UNITY_EDITOR_WIN
        public static bool TryGetMappedWindowHandle(EditorWindow window, bool requireExclusive, out IntPtr handle, out string evidence)
        {
            handle = IntPtr.Zero;
            evidence = "WINDOW_MAPPING_UNSUPPORTED_PLATFORM";
            return false;
        }
#endif

#if UNITY_EDITOR_WIN
        private static NativeWindowPixels CaptureEditorWindowWin(EditorWindow win, bool allowFallback = false, Action checkOriginalOwner = null)
        {
            try
            {
                if (win == null) return null;

                long repaintAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                checkOriginalOwner?.Invoke(); win.Repaint();

                var pos = win.position;
                if (!TryGetContentGeometry(win, out var target, out float scale, out var view, out var container))
                    throw new NativeWindowCaptureException("Cannot verify the host content geometry.", new NativeWindowPixels
                    { originalError = "WINDOW_CONTENT_RECT_UNVERIFIED", geometrySource = "GUIView/HostView unavailable" });

                IntPtr hwnd = FindMappedUnityWindow(win, target, out var mappingEvidence);
                string nativeError = hwnd == IntPtr.Zero ? "WINDOW_MAPPING_UNVERIFIED" : "PRINT_WINDOW_FAILURE_INJECTED";
                checkOriginalOwner?.Invoke();
                if (hwnd != IntPtr.Zero && RejectNativeCaptureForTesting?.Invoke(win) != true
                    && TryPrintWindowCrop(hwnd, target, out byte[] nativePng, out int width, out int height,
                        out NativeRect hwndRect, out NativeRect clientRect, out NativeRect cropRect, out bool contentRectVerified,
                        out nativeError, checkOriginalOwner))
                {
                    AfterNativeCaptureForTesting?.Invoke(win);
                    if (win == null || win.position != pos
                        || !TryGetContentGeometry(win, out var afterRect, out var afterScale, out var afterView, out var afterContainer)
                        || !SameRect(target, afterRect) || scale != afterScale
                        || !ReferenceEquals(view, afterView) || !ReferenceEquals(container, afterContainer)
                        || FindMappedUnityWindow(win, target, out _) != hwnd
                        || !GetWindowRect(hwnd, out var afterHost) || !SameRect(hwndRect, afterHost))
                        throw new NativeWindowCaptureException("Window identity or geometry changed during capture.", new NativeWindowPixels
                        {
                            windowHandle = hwnd.ToInt64(),
                            unityProcessId = Process.GetCurrentProcess().Id,
                            captureApi = "Win32.PrintWindow",
                            originalError = "WINDOW_CHANGED_DURING_CAPTURE",
                            instanceId = win == null ? 0 : FastCaptureObjectIds.ToWireId(win),
                            pixelsPerPoint = scale,
                            windowLeft = target.Left,
                            windowTop = target.Top,
                            windowRight = target.Right,
                            windowBottom = target.Bottom,
                            pixelSourceVerified = false,
                            occlusionSensitive = false,
                        });
                    return new NativeWindowPixels
                    {
                        imageData = Convert.ToBase64String(nativePng),
                        width = width,
                        height = height,
                        captureApi = "Win32.PrintWindow(PW_RENDERFULLCONTENT)",
                        windowHandle = hwnd.ToInt64(),
                        unityProcessId = Process.GetCurrentProcess().Id,
                        windowLeft = hwndRect.Left,
                        windowTop = hwndRect.Top,
                        windowRight = hwndRect.Right,
                        windowBottom = hwndRect.Bottom,
                        foreground = GetForegroundWindow() == hwnd,
                        occlusionSensitive = false,
                        pixelSourceVerified = true,
                        degraded = false,
                        degradeReason = string.Empty,
                        repaintRequestedAtUtcMs = repaintAt,
                        capturedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        instanceId = FastCaptureObjectIds.ToWireId(win),
                        pixelsPerPoint = scale,
                        mappingEvidence = mappingEvidence,
                        contentLeft = target.Left,
                        contentTop = target.Top,
                        contentRight = target.Right,
                        contentBottom = target.Bottom,
                        cropLeft = cropRect.Left,
                        cropTop = cropRect.Top,
                        cropRight = cropRect.Right,
                        cropBottom = cropRect.Bottom,
                        contentRectVerified = contentRectVerified,
                        cropComplete = width == target.Right - target.Left && height == target.Bottom - target.Top,
                        includesDecorations = SameRect(cropRect, hwndRect),
                        geometrySource = "GUIView.screenPosition+HostView.borderSize+GUIView.GetBackingScaleFactor;Win32.clientContainment",
                    };
                }

                var failure = new NativeWindowPixels
                {
                    instanceId = FastCaptureObjectIds.ToWireId(win), pixelsPerPoint = scale,
                    windowHandle = hwnd.ToInt64(), unityProcessId = Process.GetCurrentProcess().Id,
                    captureApi = "Win32.PrintWindow(PW_RENDERFULLCONTENT)",
                    windowLeft = target.Left, windowTop = target.Top, windowRight = target.Right, windowBottom = target.Bottom,
                    originalError = nativeError,
                    mappingEvidence = mappingEvidence,
                };
                if (!allowFallback)
                    throw new NativeWindowCaptureException(failure.originalError + "; screen fallback is disabled. " + mappingEvidence, failure);

                int px = Mathf.RoundToInt(pos.x);
                int py = Mathf.RoundToInt(pos.y);
                int pw = Mathf.Max(1, Mathf.RoundToInt(pos.width));
                int ph = Mathf.Max(1, Mathf.RoundToInt(pos.height));

                Color[] pixels = UnityEditorInternal.InternalEditorUtility.ReadScreenPixel(
                    new Vector2(px, py), pw, ph);

                var tex = new Texture2D(pw, ph, TextureFormat.RGBA32, false);
                tex.SetPixels(pixels);
                tex.Apply();
                byte[] png = FastCapturePixels.EncodePng(tex);
                UnityEngine.Object.DestroyImmediate(tex);
                AfterNativeCaptureForTesting?.Invoke(win);
                if (win == null || win.position != pos || (hwnd != IntPtr.Zero && FindMappedUnityWindow(win, target, out _) != hwnd))
                    throw new NativeWindowCaptureException("Window identity or geometry changed during capture.", new NativeWindowPixels
                    {
                        windowHandle = hwnd.ToInt64(),
                        unityProcessId = Process.GetCurrentProcess().Id,
                        captureApi = "InternalEditorUtility.ReadScreenPixel",
                        originalError = "WINDOW_CHANGED_DURING_CAPTURE",
                        instanceId = win == null ? 0 : FastCaptureObjectIds.ToWireId(win),
                        pixelsPerPoint = scale,
                        windowLeft = target.Left,
                        windowTop = target.Top,
                        windowRight = target.Right,
                        windowBottom = target.Bottom,
                        pixelSourceVerified = false,
                        occlusionSensitive = true,
                    });
                return new NativeWindowPixels
                {
                    imageData = Convert.ToBase64String(png),
                    width = pw,
                    height = ph,
                    captureApi = "InternalEditorUtility.ReadScreenPixel",
                    windowHandle = hwnd.ToInt64(),
                    unityProcessId = Process.GetCurrentProcess().Id,
                    foreground = hwnd != IntPtr.Zero && GetForegroundWindow() == hwnd,
                    occlusionSensitive = true,
                    pixelSourceVerified = false,
                    degraded = true,
                    degradeReason = "Native offscreen capture unavailable; screen pixels may be occluded by another window.",
                    repaintRequestedAtUtcMs = repaintAt,
                    capturedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    originalError = failure.originalError,
                    instanceId = failure.instanceId,
                    pixelsPerPoint = scale,
                };
            }
            catch (NativeWindowCaptureException) { throw; }
            catch (Exception ex)
            {
                if (checkOriginalOwner != null) throw; // Preserve exact original type/stack for the accepted Flow owner.
                throw new NativeWindowCaptureException(ex.Message, new NativeWindowPixels
                {
                    captureApi = "EditorWindow", originalError = ex.GetType().Name + ": " + ex.Message,
                    instanceId = win == null ? 0 : FastCaptureObjectIds.ToWireId(win),
                    unityProcessId = Process.GetCurrentProcess().Id,
                    pixelsPerPoint = Mathf.Max(1f, EditorGUIUtility.pixelsPerPoint),
                });
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfoHeader
        {
            public uint biSize;
            public int biWidth;
            public int biHeight;
            public ushort biPlanes;
            public ushort biBitCount;
            public uint biCompression;
            public uint biSizeImage;
            public int biXPelsPerMeter;
            public int biYPelsPerMeter;
            public uint biClrUsed;
            public uint biClrImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo { public BitmapInfoHeader bmiHeader; public uint bmiColors; }

        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);
        private const uint BiRgb = 0;
        private const uint DibRgbColors = 0;
        private const uint PwRenderFullContent = 2;
        private const int Srccopy = 0x00CC0020;

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref NativePoint point);
        [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X; public int Y; }
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetActiveWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetWindowDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeWindowPlacement
        {
            public uint Length, Flags, ShowCommand;
            public NativePoint MinPosition, MaxPosition;
            public NativeRect NormalPosition;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeMonitorInfo
        {
            public uint Size;
            public NativeRect Monitor, Work;
            public uint Flags;
        }

        [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr handle, ref NativeWindowPlacement placement);
        [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(IntPtr handle, int index);
        [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);
        [DllImport("user32.dll")] private static extern bool GetMonitorInfo(IntPtr monitor, ref NativeMonitorInfo info);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr handle);
        [DllImport("user32.dll")] private static extern IntPtr GetMenu(IntPtr handle);
        [DllImport("user32.dll")] private static extern bool AdjustWindowRectExForDpi(ref NativeRect rect, uint style, bool menu, uint extendedStyle, uint dpi);

        private static bool TryGetRestoredWindowRects(IntPtr handle, out NativeRect outer, out NativeRect client)
        {
            outer = client = default;
            try
            {
                var placement = new NativeWindowPlacement { Length = (uint)Marshal.SizeOf<NativeWindowPlacement>() };
                if (!GetWindowPlacement(handle, ref placement)) return false;
                outer = placement.NormalPosition;
                uint extendedStyle = unchecked((uint)GetWindowLong(handle, -20)); // GWL_EXSTYLE
                // Non-tool WINDOWPLACEMENT rectangles use workspace coordinates, not screen coordinates.
                if ((extendedStyle & 0x80u) == 0) // WS_EX_TOOLWINDOW
                {
                    var monitor = MonitorFromWindow(handle, 2); // MONITOR_DEFAULTTONEAREST
                    var info = new NativeMonitorInfo { Size = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
                    if (monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info)) return false;
                    int x = info.Work.Left - info.Monitor.Left, y = info.Work.Top - info.Monitor.Top;
                    outer.Left += x; outer.Right += x; outer.Top += y; outer.Bottom += y;
                }
                uint dpi = GetDpiForWindow(handle);
                uint style = unchecked((uint)GetWindowLong(handle, -16)) & ~0x20000000u; // GWL_STYLE, without WS_MINIMIZE
                var frame = new NativeRect();
                if (dpi == 0 || style == 0 || !AdjustWindowRectExForDpi(ref frame, style, GetMenu(handle) != IntPtr.Zero, extendedStyle, dpi)) return false;
                client = new NativeRect { Left = outer.Left - frame.Left, Top = outer.Top - frame.Top,
                    Right = outer.Right - frame.Right, Bottom = outer.Bottom - frame.Bottom };
                return client.Right > client.Left && client.Bottom > client.Top && Contains(outer, client);
            }
            catch (EntryPointNotFoundException) { return false; }
            catch (DllNotFoundException) { return false; }
        }

        private static object ReadWindowMember(object target, string name)
        {
            for (var type = target?.GetType(); type != null; type = type.BaseType)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                var field = type.GetField(name, flags);
                if (field != null) return field.GetValue(target);
                var property = type.GetProperty(name, flags);
                if (property != null) return property.GetValue(target);
            }
            return null;
        }

        private static bool TryGetContentGeometry(EditorWindow window, out NativeRect target, out float scale,
            out object view, out object container)
        {
            target = default; scale = 0;
            view = ReadWindowMember(window, "m_Parent");
            container = ReadWindowMember(view, "window");
            if (view == null || container == null || ReadWindowMember(view, "actualView") != (object)window
                || !(ReadWindowMember(view, "screenPosition") is Rect host)
                || !(ReadWindowMember(view, "borderSize") is RectOffset border)) return false;
            var method = view.GetType().GetMethod("GetBackingScaleFactor", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (method == null) return false;
            scale = Convert.ToSingle(method.Invoke(view, null));
            if (float.IsNaN(scale) || float.IsInfinity(scale) || scale <= 0) return false;
            var content = border.Remove(host);
            if (content.width <= 0 || content.height <= 0) return false;
            target = new NativeRect
            {
                Left = Mathf.RoundToInt(content.x * scale), Top = Mathf.RoundToInt(content.y * scale),
                Right = Mathf.RoundToInt(content.xMax * scale), Bottom = Mathf.RoundToInt(content.yMax * scale),
            };
            return true;
        }

        private static IntPtr FindMappedUnityWindow(EditorWindow window, NativeRect target, out string evidence, bool includeMinimized = false)
        {
            evidence = "Unity GUIView/ContainerWindow mapping unavailable";
            // Bind to the owning Unity container, not the smallest OS rectangle under the target's center.
            var view = ReadWindowMember(window, "m_Parent");
            var actualView = ReadWindowMember(view, "actualView") as EditorWindow;
            if (actualView != null && actualView != window) return IntPtr.Zero;
            return FindMappedUnityView(view, target, out evidence, includeMinimized);
        }

        private static IntPtr FindMappedUnityView(object view, NativeRect target, out string evidence, bool includeMinimized = false,
            IntPtr preferred = default)
        {
            evidence = "Unity GUIView/ContainerWindow mapping unavailable";
            var container = ReadWindowMember(view, "window");
            if (view == null || !(ReadWindowMember(container, "position") is Rect position)) return IntPtr.Zero;
            var scaleMethod = view.GetType().GetMethod("GetBackingScaleFactor", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (scaleMethod == null) return IntPtr.Zero;
            float scale = Convert.ToSingle(scaleMethod.Invoke(view, null));
            if (scale <= 0 || float.IsNaN(scale) || float.IsInfinity(scale)) return IntPtr.Zero;
            var expected = new NativeRect
            {
                Left = Mathf.RoundToInt(position.x * scale), Top = Mathf.RoundToInt(position.y * scale),
                Right = Mathf.RoundToInt(position.xMax * scale), Bottom = Mathf.RoundToInt(position.yMax * scale),
            };
            IntPtr match = IntPtr.Zero;
            int count = 0;
            var candidates = new List<string>();
            EnumWindows((handle, _) =>
            {
                if (preferred != IntPtr.Zero && handle != preferred) return true;
                GetWindowThreadProcessId(handle, out uint owner);
                if (owner != (uint)Process.GetCurrentProcess().Id || !IsWindowVisible(handle)) return true;
                bool iconic = IsIconic(handle);
                NativeRect outer, client;
                if (iconic)
                {
                    if (!includeMinimized || !TryGetRestoredWindowRects(handle, out outer, out client)) return true;
                }
                else
                {
                    if (!GetWindowRect(handle, out outer)) return true;
                    var origin = new NativePoint();
                    if (!GetClientRect(handle, out client) || !ClientToScreen(handle, ref origin)) return true;
                    client.Right += origin.X; client.Bottom += origin.Y; client.Left = origin.X; client.Top = origin.Y;
                }
                if (candidates.Count < 16)
                    candidates.Add(handle.ToInt64() + ":iconic=" + iconic + ",outer=" + RectText(outer) + ",client=" + RectText(client));
                if (!Contains(outer, target)) return true;
                if (!SameRect(expected, outer) && !SameRect(expected, client)) return true;
                match = handle;
                count++;
                return true;
            }, IntPtr.Zero);
            evidence = "target=" + RectText(target) + ";container=" + RectText(expected) + ";matches=" + count
                + ";pid=" + Process.GetCurrentProcess().Id + ";candidates=[" + string.Join(";", candidates) + "]";
            return count == 1 ? match : IntPtr.Zero;
        }

        public static bool TryGetMappedWindowHandle(EditorWindow window, bool requireExclusive, out IntPtr handle, out string evidence)
            => TryGetMappedWindowHandleCore(window, requireExclusive, false, out handle, out evidence);

        private static bool HasExclusiveContainer(EditorWindow window, object container) => !window.docked &&
            !Resources.FindObjectsOfTypeAll<EditorWindow>().Any(other => other != window &&
                ReferenceEquals(container, ReadWindowMember(ReadWindowMember(other, "m_Parent"), "window")));

        private static bool TryGetMappedWindowHandleCore(EditorWindow window, bool requireExclusive, bool includeMinimized,
            out IntPtr handle, out string evidence)
        {
            handle = IntPtr.Zero;
            evidence = "WINDOW_MAPPING_UNAVAILABLE";
            if (window == null || !RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;
            var container = ReadWindowMember(ReadWindowMember(window, "m_Parent"), "window");
            if (container == null) return false;
            if (requireExclusive && !HasExclusiveContainer(window, container))
            {
                evidence = "WINDOW_CONTAINER_NOT_EXCLUSIVE";
                return false;
            }
            var view = ReadWindowMember(window, "m_Parent");
            var scaleMethod = view?.GetType().GetMethod("GetBackingScaleFactor", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (scaleMethod == null) return false;
            float scale = Convert.ToSingle(scaleMethod.Invoke(view, null));
            if (scale <= 0 || float.IsNaN(scale) || float.IsInfinity(scale)) return false;
            var position = window.position;
            var target = new NativeRect
            {
                Left = Mathf.RoundToInt(position.x * scale), Top = Mathf.RoundToInt(position.y * scale),
                Right = Mathf.RoundToInt(position.xMax * scale), Bottom = Mathf.RoundToInt(position.yMax * scale),
            };
            handle = FindMappedUnityWindow(window, target, out evidence, includeMinimized);
            return handle != IntPtr.Zero;
        }

        private static string RectText(NativeRect rect) => $"{rect.Left},{rect.Top},{rect.Right},{rect.Bottom}";
        private static bool Contains(NativeRect outer, NativeRect inner) =>
            inner.Left >= outer.Left && inner.Top >= outer.Top && inner.Right <= outer.Right && inner.Bottom <= outer.Bottom;

        private static bool SameRect(NativeRect a, NativeRect b) =>
            a.Left == b.Left && a.Top == b.Top && a.Right == b.Right && a.Bottom == b.Bottom;

        private static bool TryPrintWindowCrop(
            IntPtr hwnd,
            NativeRect target,
            out byte[] png,
            out int cropWidth,
            out int cropHeight,
            out NativeRect hwndRect,
            out NativeRect clientRect,
            out NativeRect cropRect,
            out bool contentRectVerified,
            out string originalError, Action checkOriginalOwner = null)
        {
            checkOriginalOwner?.Invoke(); png = null;
            originalError = "WINDOW_GEOMETRY_UNVERIFIED";
            cropWidth = cropHeight = 0;
            hwndRect = default;
            clientRect = default;
            cropRect = default;
            contentRectVerified = false;
            if (!GetWindowRect(hwnd, out hwndRect)) return false;
            if (!Contains(hwndRect, target)) return false;
            var clientOrigin = new NativePoint();
            if (!GetClientRect(hwnd, out clientRect) || !ClientToScreen(hwnd, ref clientOrigin))
            {
                originalError = "WINDOW_CONTENT_RECT_UNVERIFIED";
                return false;
            }
            clientRect.Left += clientOrigin.X;
            clientRect.Top += clientOrigin.Y;
            clientRect.Right += clientOrigin.X;
            clientRect.Bottom += clientOrigin.Y;
            // Geometry provenance is checked by the caller. Client containment is not equality:
            // a docked content view occupies only part of its native container.
            contentRectVerified = Contains(clientRect, target);
            int width = Math.Max(1, hwndRect.Right - hwndRect.Left);
            int height = Math.Max(1, hwndRect.Bottom - hwndRect.Top);
            var info = new BitmapInfo
            {
                bmiHeader = new BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(), biWidth = width, biHeight = -height,
                    biPlanes = 1, biBitCount = 32, biCompression = BiRgb, biSizeImage = (uint)(width * height * 4),
                }
            };
            checkOriginalOwner?.Invoke(); IntPtr windowDc = GetWindowDC(hwnd);
            IntPtr memoryDc = IntPtr.Zero;
            IntPtr bitmap = IntPtr.Zero;
            IntPtr previous = IntPtr.Zero;
            try
            {
                originalError = "GDI_CAPTURE_BUFFER_UNAVAILABLE";
                checkOriginalOwner?.Invoke(); memoryDc = CreateCompatibleDC(windowDc);
                checkOriginalOwner?.Invoke(); bitmap = CreateDIBSection(windowDc, ref info, DibRgbColors, out IntPtr bits, IntPtr.Zero, 0);
                if (memoryDc == IntPtr.Zero || bitmap == IntPtr.Zero || bits == IntPtr.Zero) return false;
                checkOriginalOwner?.Invoke(); previous = SelectObject(memoryDc, bitmap);
                checkOriginalOwner?.Invoke(); if (!PrintWindow(hwnd, memoryDc, PwRenderFullContent))
                {
                    // Read immediately, before GDI cleanup or other P/Invoke calls replace the error.
                    originalError = "PRINT_WINDOW_FAILED:" + Marshal.GetLastWin32Error();
                    return false;
                }
                originalError = "";
                var bgra = new byte[width * height * 4];
                Marshal.Copy(bits, bgra, 0, bgra.Length);
                int left = Mathf.Clamp(target.Left - hwndRect.Left, 0, width - 1);
                int top = Mathf.Clamp(target.Top - hwndRect.Top, 0, height - 1);
                int right = Mathf.Clamp(target.Right - hwndRect.Left, left + 1, width);
                int bottom = Mathf.Clamp(target.Bottom - hwndRect.Top, top + 1, height);
                cropRect = new NativeRect
                {
                    Left = hwndRect.Left + left,
                    Top = hwndRect.Top + top,
                    Right = hwndRect.Left + right,
                    Bottom = hwndRect.Top + bottom,
                };
                cropWidth = right - left;
                cropHeight = bottom - top;
                var rgba = new byte[cropWidth * cropHeight * 4];
                for (int y = 0; y < cropHeight; y++)
                {
                    for (int x = 0; x < cropWidth; x++)
                    {
                        int src = ((top + y) * width + left + x) * 4;
                        int dst = ((cropHeight - 1 - y) * cropWidth + x) * 4;
                        rgba[dst] = bgra[src + 2]; rgba[dst + 1] = bgra[src + 1]; rgba[dst + 2] = bgra[src]; rgba[dst + 3] = 255;
                    }
                }
                checkOriginalOwner?.Invoke(); var texture = new Texture2D(cropWidth, cropHeight, TextureFormat.RGBA32, false);
                try
                {
                    checkOriginalOwner?.Invoke(); texture.LoadRawTextureData(rgba);
                    checkOriginalOwner?.Invoke();
                    FastCaptureNative.CurrentOwnership?.progress?.Invoke("encoding");
                    texture.Apply(); png = FastCapturePixels.EncodePng(texture);
                }
                finally { FastCaptureNative.ReleaseOwned(checkOriginalOwner, () => UnityEngine.Object.DestroyImmediate(texture)); }
                return png != null && png.Length > 0;
            }
            finally
            {
                if (previous != IntPtr.Zero && memoryDc != IntPtr.Zero) FastCaptureNative.ReleaseOwned(checkOriginalOwner, () => { if (SelectObject(memoryDc, previous) == IntPtr.Zero && checkOriginalOwner != null) throw new InvalidOperationException("FLOW_SNAPSHOT_GDI_RESTORE_UNVERIFIED"); });
                if (bitmap != IntPtr.Zero) FastCaptureNative.ReleaseOwned(checkOriginalOwner, () => { if (!DeleteObject(bitmap) && checkOriginalOwner != null) throw new InvalidOperationException("FLOW_SNAPSHOT_GDI_BITMAP_RELEASE_UNVERIFIED"); });
                if (memoryDc != IntPtr.Zero) FastCaptureNative.ReleaseOwned(checkOriginalOwner, () => { if (!DeleteDC(memoryDc) && checkOriginalOwner != null) throw new InvalidOperationException("FLOW_SNAPSHOT_GDI_DC_RELEASE_UNVERIFIED"); });
                if (windowDc != IntPtr.Zero) FastCaptureNative.ReleaseOwned(checkOriginalOwner, () => { if (ReleaseDC(hwnd, windowDc) == 0 && checkOriginalOwner != null) throw new InvalidOperationException("FLOW_SNAPSHOT_GDI_WINDOW_DC_RELEASE_UNVERIFIED"); });
            }
        }
#endif
    }
}
