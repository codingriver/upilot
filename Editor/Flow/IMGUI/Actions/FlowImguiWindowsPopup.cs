#if UNITY_EDITOR_WIN
using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using UnityEditor;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Routes one committed Popup interaction through the modal Win32 message loop.</summary>
    internal sealed class FlowImguiWindowsPopup : IDisposable
    {
        private const uint MenuMode = 0x4;
        private const uint PopupMenuMode = 0x10;
        private const uint OwnerWindow = 4;
        private const uint GetPopupMenuHandle = 0x01E1;
        private const uint MenuItemByPosition = 0x0400;
        private const uint MenuItemHighlighted = 0x0080;
        private readonly object _gate = new();
        private readonly IntPtr _host;
        private readonly uint _thread, _process;
        private readonly Task<string> _dispatch;
        private bool _disposed;

        internal FlowImguiWindowsPopup(EditorWindow window, int option, int optionCount, long deadlineUtcMs)
        {
            if (deadlineUtcMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
                throw new InvalidOperationException("FLOW_ORIGINAL_PHASE_DEADLINE_EXPIRED");
            if (!UPilotDesktopFocus.HasFocus(window)
                || !UPilotWindowDiagnostics.TryGetFocusedWindowHandle(window, out _host, out _))
                throw new InvalidOperationException("FLOW_IMGUI_POPUP_HOST_UNVERIFIED");
            _thread = GetWindowThreadProcessId(_host, out _process);
            if (_thread == 0 || !TryReadThread(out var info) || (info.flags & (MenuMode | PopupMenuMode)) != 0
                || FindMenu() != IntPtr.Zero)
                throw new InvalidOperationException("FLOW_IMGUI_POPUP_BASELINE_OCCUPIED");
            // Unity can stay inside the OS menu loop until Return. The worker observes only
            // frozen Win32 identities and posts the pre-authorized key sequence once.
            _dispatch = Task.Run(() => DispatchWhenOpen(option, optionCount, deadlineUtcMs));
        }

        internal bool TryReadDispatch(out string receipt)
        {
            receipt = null;
            if (!_dispatch.IsCompleted) return false;
            receipt = _dispatch.GetAwaiter().GetResult();
            return true;
        }

        private async Task<string> DispatchWhenOpen(int option, int optionCount, long deadlineUtcMs)
        {
            IntPtr opened = IntPtr.Zero;
            int previouslyHighlighted = -2;
            int navigationKeys = 0;
            while (true)
            {
                IntPtr menu = IntPtr.Zero;
                lock (_gate)
                {
                    if (_disposed) return "";
                    if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deadlineUtcMs)
                        throw new InvalidOperationException(opened == IntPtr.Zero
                            ? "FLOW_IMGUI_POPUP_NOT_OBSERVED" : "FLOW_IMGUI_POPUP_HIGHLIGHT_UNVERIFIED");
                    menu = ObserveMenu();
                    if (opened != IntPtr.Zero && menu != opened)
                        throw new InvalidOperationException("FLOW_IMGUI_POPUP_DISPATCH_TARGET_CHANGED");
                    opened = menu;
                }

                // Wait for the OS to process each arrow before choosing the next key.
                // The menu can start without any highlighted item.
                if (menu != IntPtr.Zero && SendMessageTimeout(menu, GetPopupMenuHandle, IntPtr.Zero, IntPtr.Zero,
                        0x0002, 50, out IntPtr nativeMenu) != IntPtr.Zero && nativeMenu != IntPtr.Zero)
                {
                    if (GetMenuItemCount(nativeMenu) != optionCount)
                        throw new InvalidOperationException("FLOW_IMGUI_POPUP_ITEMS_CHANGED");
                    var highlighted = FindHighlightedItem(nativeMenu, optionCount);
                    lock (_gate)
                    {
                        if (_disposed) return "";
                        if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deadlineUtcMs || ObserveMenu() != opened)
                            throw new InvalidOperationException("FLOW_IMGUI_POPUP_DISPATCH_TARGET_CHANGED");
                        if (highlighted == option)
                        {
                            PostKey(menu, 0x0D);
                            return $"windows-popup:arrows={navigationKeys}:highlighted={highlighted}:return-posted";
                        }
                        if (highlighted != previouslyHighlighted)
                        {
                            if (navigationKeys >= optionCount)
                                throw new InvalidOperationException("FLOW_IMGUI_POPUP_OPTION_UNREACHABLE");
                            PostKey(menu, highlighted < option ? 0x28 : 0x26);
                            previouslyHighlighted = highlighted;
                            navigationKeys++;
                        }
                    }
                }
                await Task.Delay(15).ConfigureAwait(false);
            }
        }

        public void Dispose()
        {
            lock (_gate) _disposed = true;
            // Observe a late worker fault even when the original Step has already failed.
            _ = _dispatch.ContinueWith(task => { _ = task.Exception; }, TaskScheduler.Default);
        }

        private IntPtr ObserveMenu()
        {
            if (GetForegroundWindow() != _host
                || GetWindowThreadProcessId(_host, out uint process) != _thread || process != _process)
                throw new InvalidOperationException("FLOW_IMGUI_POPUP_HOST_CHANGED");
            if (!TryReadThread(out var info) || (info.flags & PopupMenuMode) == 0) return IntPtr.Zero;
            if (!IsOriginalOwner(info.menuOwner))
                throw new InvalidOperationException("FLOW_IMGUI_POPUP_OWNER_CHANGED");
            return FindMenu();
        }

        private static int FindHighlightedItem(IntPtr menu, int count)
        {
            for (int i = 0; i < count; i++)
            {
                uint state = GetMenuState(menu, (uint)i, MenuItemByPosition);
                if (state == uint.MaxValue) throw new InvalidOperationException("FLOW_IMGUI_POPUP_ITEM_UNVERIFIED");
                if ((state & MenuItemHighlighted) != 0) return i;
            }
            return -1;
        }

        private static void PostKey(IntPtr menu, int key)
        {
            uint flags = 1 | (MapVirtualKey((uint)key, 0) << 16);
            if (!PostMessage(menu, 0x0100, new IntPtr(key), new IntPtr(unchecked((int)flags))))
                throw new InvalidOperationException($"FLOW_IMGUI_POPUP_KEY_DISPATCH_FAILED win32Error={Marshal.GetLastWin32Error()}");
        }

        private bool IsOriginalOwner(IntPtr owner)
        {
            for (IntPtr candidate = _host; candidate != IntPtr.Zero; candidate = GetWindow(candidate, OwnerWindow))
            {
                if (GetWindowThreadProcessId(candidate, out var process) != _thread || process != _process) break;
                if (candidate == owner) return true;
            }
            return false;
        }

        private IntPtr FindMenu()
        {
            var menu = IntPtr.Zero;
            var name = new StringBuilder(32);
            EnumWindows((handle, _) => {
                if (GetWindowThreadProcessId(handle, out uint process) != _thread || process != _process
                    || !IsWindowVisible(handle) || GetClassName(handle, name, name.Capacity) == 0 || name.ToString() != "#32768")
                    return true;
                if (menu == IntPtr.Zero) { menu = handle; return true; }
                menu = new IntPtr(-1);
                return false;
            }, IntPtr.Zero);
            if (menu == new IntPtr(-1)) throw new InvalidOperationException("FLOW_IMGUI_POPUP_AMBIGUOUS");
            return menu;
        }

        private bool TryReadThread(out ThreadInfo info)
        {
            info = new ThreadInfo { size = (uint)Marshal.SizeOf<ThreadInfo>() };
            return GetGUIThreadInfo(_thread, ref info);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ThreadInfo
        {
            public uint size, flags;
            public IntPtr active, focus, capture, menuOwner, moveSize, caret;
            public int left, top, right, bottom;
        }

        private delegate bool WindowCallback(IntPtr handle, IntPtr parameter);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr handle, uint command);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint process);
        [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref ThreadInfo info);
        [DllImport("user32.dll")] private static extern bool EnumWindows(WindowCallback callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder name, int size);
        [DllImport("user32.dll")] private static extern uint MapVirtualKey(uint key, uint mapType);
        [DllImport("user32.dll")] private static extern IntPtr SendMessageTimeout(IntPtr handle, uint message, IntPtr word, IntPtr data, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll")] private static extern int GetMenuItemCount(IntPtr menu);
        [DllImport("user32.dll")] private static extern uint GetMenuState(IntPtr menu, uint position, uint flags);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr handle, uint message, IntPtr key, IntPtr flags);
    }
}
#endif
