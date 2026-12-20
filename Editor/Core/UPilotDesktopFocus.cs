using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEditor;
using UnityEditorInternal;

namespace CodingRiver.UPilot
{
    /// <summary>Explicit focus precondition for an already authorized Editor window. No polling or input replay.</summary>
    public static class UPilotDesktopFocus
    {
        // Fault injection can only reject activation; it cannot fabricate foreground evidence.
        internal static Func<EditorWindow, bool> RejectActivationForTesting;
#if UNITY_EDITOR_WIN
        internal static Action<EditorWindow> AfterForegroundActivationForTesting;
#endif
        public static bool HasFocus(EditorWindow window)
        {
            if (window == null || EditorWindow.focusedWindow != window) return false;
#if UNITY_EDITOR_WIN
            return UPilotWindowDiagnostics.TryGetFocusedWindowHandle(window, out var handle, out _)
                && GetForegroundWindow() == handle;
#else
            return InternalEditorUtility.isApplicationActive;
#endif
        }

        public static void Ensure(EditorWindow window, Action guard)
        {
            if (guard == null) throw new ArgumentNullException(nameof(guard));
            guard();
            if (window == null) throw new InvalidOperationException("UNITY_DESKTOP_FOCUS_TARGET_LOST");
            if (HasFocus(window)) return;
            if (RejectActivationForTesting?.Invoke(window) == true)
                throw new InvalidOperationException("UNITY_DESKTOP_FOCUS_DENIED");
            if (EditorWindow.focusedWindow != window) { guard(); window.Focus(); guard(); }
#if UNITY_EDITOR_WIN
            Action activationGuard = guard;
            if (!UPilotWindowDiagnostics.ObserveFocusedHost(window, out var handle, out var mapping, out var container, out var failure))
            {
                if (failure != UPilotWindowDiagnostics.FocusHostFailure.NoActiveHwnd ||
                    !UPilotWindowDiagnostics.TryResolveExclusiveFocusHost(window, container, out handle, out mapping))
                    throw new InvalidOperationException("UNITY_DESKTOP_FOCUS_WINDOW_UNVERIFIED " + mapping);
                // Scoped to this call. Revalidate before each native effect, even inside cross-thread activation.
                activationGuard = () => {
                    guard();
                    if (!UPilotWindowDiagnostics.TryResolveExclusiveFocusHost(window, container, out var current, out var reason) ||
                        current != handle || GetWindowThreadProcessId(handle, out uint pid) != GetCurrentThreadId() || pid != GetCurrentProcessId())
                        throw new InvalidOperationException("UNITY_DESKTOP_FOCUS_WINDOW_OWNER_CHANGED " + reason);
                    if (!IsWindowEnabled(handle)) throw new InvalidOperationException("UNITY_DESKTOP_FOCUS_WINDOW_DISABLED");
                };
            }
            activationGuard();
            var foregroundBefore = GetForegroundWindow();
            var captureBefore = ObserveMouseCapture(GetWindowThreadProcessId(foregroundBefore, out _));
            bool targetWasForeground = foregroundBefore == handle;
            if (!targetWasForeground) ActivateForeground(handle, activationGuard, captureBefore, out targetWasForeground);
            AfterForegroundActivationForTesting?.Invoke(window);
            // Native activation can redirect Unity to another view in the same Editor thread.
            // Restore it once; the exact foreground check below still decides success.
            activationGuard();
            if (EditorWindow.focusedWindow != window) { activationGuard(); window.Focus(); activationGuard(); }
            bool verified = UPilotWindowDiagnostics.TryGetFocusedWindowHandle(window, out var confirmed, out _) &&
                confirmed == handle && GetForegroundWindow() == handle;
#else
            bool verified = HasFocus(window);
#endif
            if (!verified)
            {
#if UNITY_EDITOR_WIN
                // Failure-only observation distinguishes OS foreground loss from Unity view/mapping loss.
                var observedForeground = GetForegroundWindow();
                uint observedThread = GetWindowThreadProcessId(observedForeground, out uint observedProcess);
                bool mapped = UPilotWindowDiagnostics.TryGetFocusedWindowHandle(window, out var observedHandle, out var observedMapping);
                var foregroundLoss = DescribeForegroundLoss(handle, observedForeground, targetWasForeground);
                var input = DescribeDesktopInput(ObservePressedKeys(), captureBefore, ObserveMouseCapture(observedThread));
                throw new InvalidOperationException($"UNITY_DESKTOP_FOCUS_DENIED{foregroundLoss} targetHwnd={handle.ToInt64()} foregroundHwnd={observedForeground.ToInt64()} foregroundThread={observedThread} foregroundProcess={observedProcess} editorTargetFocused={EditorWindow.focusedWindow == window} mapped={mapped} mappedHwnd={observedHandle.ToInt64()} mapping={observedMapping} {input}");
#else
                throw new InvalidOperationException("UNITY_DESKTOP_FOCUS_DENIED");
#endif
            }
        }

#if UNITY_EDITOR_WIN
        private static bool ActivateForeground(IntPtr handle, Action guard, MouseCaptureObservation captureBefore, out bool targetWasForeground)
        {
            guard();
            bool nativeResult = SetForegroundWindow(handle);
            guard();
            targetWasForeground = GetForegroundWindow() == handle;
            if (!targetWasForeground)
            {
                bool acquiredBeforeDetach = AcquireForeground(handle, guard, captureBefore);
                targetWasForeground = GetForegroundWindow() == handle || acquiredBeforeDetach;
            }
            return nativeResult; // First native call, not the outcome; always read the foreground HWND back.
        }

        internal static MainWindowFocusResult EnsureMainWindow(int targetPid, long hwnd, Action guard)
        {
            guard();
            var handle = new IntPtr(hwnd);
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            void ValidateTarget()
            {
                guard();
                if (handle == IntPtr.Zero || process.Id != targetPid ||
                    GetWindowThreadProcessId(handle, out uint pid) != GetCurrentThreadId() || pid != targetPid ||
                    process.MainWindowHandle != handle)
                    throw new InvalidOperationException("WINDOW_IDENTITY_CHANGED");
                if (!IsWindowEnabled(handle)) throw new InvalidOperationException("UNITY_DESKTOP_FOCUS_WINDOW_DISABLED");
            }
            ValidateTarget();
            var before = GetForegroundWindow();
            var result = new MainWindowFocusResult { beforeHwnd = before.ToInt64() };
            if (before != handle)
            {
                if (IsIconic(handle)) ShowWindow(handle, 9); // SW_RESTORE only for a minimized window.
                var foreground = GetForegroundWindow();
                if (foreground != handle)
                    result.setForegroundResult = ActivateForeground(handle, ValidateTarget,
                        ObserveMouseCapture(GetWindowThreadProcessId(foreground, out _)), out _);
                result.requestIssued = true;
            }
            ValidateTarget();
            var after = GetForegroundWindow();
            result.foregroundHwnd = after.ToInt64();
            GetWindowThreadProcessId(after, out uint foregroundPid);
            result.foregroundPid = (int)foregroundPid;
            return result;
        }
        [DllImport("user32.dll")] private static extern bool IsWindowEnabled(IntPtr handle);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command);
        private static bool AcquireForeground(IntPtr handle, Action guard, MouseCaptureObservation captureBefore)
        {
            var foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) throw new InvalidOperationException("UNITY_DESKTOP_FOCUS_FOREGROUND_UNKNOWN");
            uint foregroundThread = GetWindowThreadProcessId(foreground, out uint foregroundProcess);
            uint currentThread = GetCurrentThreadId();
            uint targetThread = GetWindowThreadProcessId(handle, out uint targetProcess);
            if (targetProcess != GetCurrentProcessId() || targetThread != currentThread)
                throw new InvalidOperationException("UNITY_DESKTOP_FOCUS_WINDOW_OWNER_CHANGED");
            if (foregroundThread == currentThread) return false;
            // Only the cross-thread attachment resets keyboard state; same-thread view repair does not.
            var pressedKeys = ObservePressedKeys();
            if (pressedKeys.Count != 0)
            {
                var input = DescribeDesktopInput(pressedKeys, captureBefore, ObserveMouseCapture(foregroundThread));
                throw new InvalidOperationException($"UNITY_DESKTOP_FOCUS_INPUT_HELD virtualKey=0x{pressedKeys[0]:X2} {input}");
            }
            guard();
            if (!AttachThreadInput(currentThread, foregroundThread, true))
            {
                // Capture immediately: later native calls can replace the original failure evidence.
                int nativeError = Marshal.GetLastWin32Error();
                var input = DescribeDesktopInput(pressedKeys, captureBefore, ObserveMouseCapture(foregroundThread));
                throw new InvalidOperationException($"UNITY_DESKTOP_FOCUS_ATTACH_DENIED win32Error={nativeError} currentThread={currentThread} targetThread={targetThread} targetProcess={targetProcess} targetHwnd={handle.ToInt64()} foregroundThread={foregroundThread} foregroundProcess={foregroundProcess} foregroundHwnd={foreground.ToInt64()} {input}");
            }
            Exception originalFailure = null;
            try
            {
                guard();
                SetForegroundWindow(handle);
                guard();
                return GetForegroundWindow() == handle;
            }
            catch (Exception error) { originalFailure = error; throw; }
            finally
            {
                if (!AttachThreadInput(currentThread, foregroundThread, false))
                {
                    int nativeError = Marshal.GetLastWin32Error();
                    var failure = new InvalidOperationException($"UNITY_DESKTOP_FOCUS_DETACH_FAILED win32Error={nativeError} currentThread={currentThread} foregroundThread={foregroundThread}", originalFailure);
                    Logger.LogException(failure);
                    if (originalFailure == null) throw failure;
                }
            }
        }
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint processId);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool AttachThreadInput(uint from, uint to, bool attach);
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
        [DllImport("kernel32.dll")] private static extern uint GetCurrentProcessId();

        private static readonly (int Key, string Name)[] MouseButtons = {
            (0x01, "鼠标左键"), (0x02, "鼠标右键"), (0x04, "鼠标中键"),
            (0x05, "鼠标侧键 X1"), (0x06, "鼠标侧键 X2")
        };

        internal readonly struct MouseCaptureObservation
        {
            internal readonly bool Known;
            internal readonly uint ObservedThread, CaptureProcess;
            internal readonly IntPtr Window;

            internal MouseCaptureObservation(uint observedThread, bool known, IntPtr window = default, uint captureProcess = 0)
            {
                ObservedThread = observedThread;
                Known = known;
                Window = window;
                CaptureProcess = captureProcess;
            }
        }

        private static IReadOnlyList<int> ObservePressedKeys()
        {
            List<int> pressed = null;
            for (int key = 1; key < 256; key++)
                if ((GetAsyncKeyState(key) & 0x8000) != 0)
                    (pressed ??= new List<int>()).Add(key);
            return (IReadOnlyList<int>)pressed ?? Array.Empty<int>();
        }

        private static MouseCaptureObservation ObserveMouseCapture(uint foregroundThread)
        {
            var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
            if (foregroundThread == 0 || !GetGUIThreadInfo(foregroundThread, ref info))
                return new MouseCaptureObservation(foregroundThread, false);

            uint captureProcess = 0;
            if (info.Capture != IntPtr.Zero) GetWindowThreadProcessId(info.Capture, out captureProcess);
            return new MouseCaptureObservation(foregroundThread, true, info.Capture, captureProcess);
        }

        internal static string DescribeForegroundLoss(IntPtr target, IntPtr actual, bool targetWasForeground) =>
            targetWasForeground && actual != IntPtr.Zero && actual != target
                ? " [FOREGROUND_LOST] 已观察到 Unity 目标窗口进入前台，结束检查时前台已切换。"
                : "";

        internal static string DescribeDesktopInput(IReadOnlyList<int> pressed, MouseCaptureObservation before, MouseCaptureObservation after)
        {
            var mouse = MouseButtons.Where(button => pressed.Contains(button.Key))
                .Select(button => $"{button.Name}(0x{button.Key:X2})").ToArray();
            var keyboard = pressed.Where(key => !MouseButtons.Any(button => button.Key == key) && !IsCombinedModifier(key, pressed))
                .Select(key => $"{KeyName(key)}(0x{key:X2})").ToArray();
            var details = new List<string>();
            if (mouse.Length != 0) details.Add("[MOUSE_BUTTON_HELD]");
            if (keyboard.Length != 0) details.Add("[KEYBOARD_KEY_HELD]");
            if (after.Known && after.Window != IntPtr.Zero) details.Add("[MOUSE_CAPTURED]");
            // Both snapshots describe the sampled foreground thread. A different capture HWND is
            // an observed change; these samples do not establish how a window obtained capture.
            if (before.Known && after.Known && before.Window != after.Window) details.Add("[MOUSE_CAPTURE_CHANGED]");
            var otherButtons = mouse.Length > 0 && mouse.Length < MouseButtons.Length ? "，其余未检测到按下" : "";
            details.Add($"鼠标按键={DescribePressed(mouse)}{otherButtons}");
            details.Add($"键盘按键={DescribePressed(keyboard)}");
            details.Add($"捕获前={DescribeCapture(before)} 捕获后={DescribeCapture(after)}");
            return string.Join(" ", details);
        }

        private static string DescribePressed(string[] controls) => controls.Length == 0 ? "未检测到按下" : string.Join("、", controls) + " 按下";

        private static string DescribeCapture(MouseCaptureObservation capture)
        {
            if (!capture.Known) return $"未知(thread={capture.ObservedThread})";
            if (capture.Window == IntPtr.Zero) return $"未捕获(thread={capture.ObservedThread})";
            return $"已捕获(hwnd={capture.Window.ToInt64()} pid={capture.CaptureProcess} thread={capture.ObservedThread})";
        }

        private static bool IsCombinedModifier(int key, IReadOnlyList<int> pressed) => key switch {
            0x10 => pressed.Contains(0xA0) || pressed.Contains(0xA1),
            0x11 => pressed.Contains(0xA2) || pressed.Contains(0xA3),
            0x12 => pressed.Contains(0xA4) || pressed.Contains(0xA5),
            _ => false
        };

        private static string KeyName(int key)
        {
            if (key >= 0x30 && key <= 0x39 || key >= 0x41 && key <= 0x5A) return ((char)key).ToString();
            if (key >= 0x70 && key <= 0x87) return $"F{key - 0x6F}";
            if (key >= 0x60 && key <= 0x69) return $"小键盘 {key - 0x60}";
            return key switch {
                0x08 => "Backspace", 0x09 => "Tab", 0x0D => "Enter", 0x10 => "Shift", 0x11 => "Ctrl", 0x12 => "Alt",
                0x1B => "Esc", 0x20 => "空格", 0x21 => "Page Up", 0x22 => "Page Down", 0x23 => "End", 0x24 => "Home",
                0x25 => "左方向键", 0x26 => "上方向键", 0x27 => "右方向键", 0x28 => "下方向键", 0x2D => "Insert", 0x2E => "Delete",
                0x5B => "左 Win", 0x5C => "右 Win", 0xA0 => "左 Shift", 0xA1 => "右 Shift", 0xA2 => "左 Ctrl", 0xA3 => "右 Ctrl",
                0xA4 => "左 Alt", 0xA5 => "右 Alt", _ => "虚拟键"
            };
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GuiThreadInfo
        {
            internal uint Size, Flags;
            internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
            internal int CaretLeft, CaretTop, CaretRight, CaretBottom;
        }

        [DllImport("user32.dll")]
        private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);
#endif
    }
}
