using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class ExpectedModalPayload
    {
        public string title;
        public string[] buttons;
        public string clickButton;
    }

    [Serializable]
    public sealed class ModalObservationPayload
    {
        public string commandId;
        public bool terminal;
        public bool commandReturned;
        public bool waitingForModalUi;
        public bool actionAttempted;
        public bool actionPosted;
        public bool budgetElapsed;
        public int observationTimeoutMs;
        public int checkIntervalMs;
        public long observationDeadlineUtcMs;
        public string state = "command_pending";
        public string targetInstanceId;
        public string targetTitle;
        public int processId;
        public long ownerWindowHandle;
        public long modalWindowHandle;
        public string title;
        public string modalClass;
        public string[] buttons = Array.Empty<string>();
        public string resultJson;
        public string error;
        public string nextAction = "Query unity_operation_get with the same commandId; do not repeat the command.";

        internal ModalObservationPayload Copy()
        {
            var copy = (ModalObservationPayload)MemberwiseClone();
            copy.buttons = buttons == null ? Array.Empty<string>() : (string[])buttons.Clone();
            return copy;
        }
    }

    public static class UPilotModalObserver
    {
        internal const int Capacity = 256;
        private static readonly object Gate = new object();
        private static readonly Dictionary<string, Watch> Watches = new Dictionary<string, Watch>();

        public sealed class Watch : IDisposable
        {
            private readonly object _gate = new object();
            private readonly ExpectedModalPayload _expected;
            private readonly bool _escapeMenu;
            private readonly long _deadline;
            private readonly ModalObservationPayload _state;
            private readonly Func<List<ModalWindow>> _scan;
            private readonly Func<ModalWindow, bool> _ownsModal;
            private readonly Func<IntPtr, uint, IntPtr, IntPtr, bool> _post;
            private Timer _timer;
            private bool _observing, _forceEscape;
            private Exception _failure;
            internal Exception Failure { get { lock (_gate) return _failure; } }
            private readonly TaskCompletionSource<bool> _observationEnded =
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            internal Task ObservationEnded => _observationEnded.Task;

            internal Watch(string id, IntPtr owner, string targetId, string targetTitle, ExpectedModalPayload expected, bool escapeMenu, int budgetMs, int checkIntervalMs,
                Func<List<ModalWindow>> scan = null, Func<ModalWindow, bool> ownsModal = null,
                Func<IntPtr, uint, IntPtr, IntPtr, bool> post = null)
            {
                _expected = expected == null ? null : new ExpectedModalPayload {
                    title = expected.title, clickButton = expected.clickButton, buttons = expected.buttons == null ? null : (string[])expected.buttons.Clone()
                };
                _escapeMenu = escapeMenu;
                budgetMs = Math.Max(500, Math.Min(budgetMs, 30000));
                checkIntervalMs = Math.Min(budgetMs / 2, Math.Max(50, Math.Min(checkIntervalMs, 1000)));
                _deadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + budgetMs;
                _state = new ModalObservationPayload
                {
                    commandId = id, processId = Process.GetCurrentProcess().Id,
                    ownerWindowHandle = owner.ToInt64(), targetInstanceId = targetId ?? "", targetTitle = targetTitle ?? "",
                    observationTimeoutMs = budgetMs, checkIntervalMs = checkIntervalMs,
                    observationDeadlineUtcMs = _deadline,
                };
                // Capture Editor/localization facts before the worker starts.
                string unsavedTitle = targetTitle + " - " + L10n.Tr("Unsaved Changes Detected");
                int pid = _state.processId;
                _scan = scan ?? (() => RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? FindModals(pid, owner, targetTitle, unsavedTitle) : new List<ModalWindow>());
                _ownsModal = ownsModal ?? (modal => OwnedModal(modal.Handle, pid, owner, targetTitle, unsavedTitle));
                _post = post ?? PostMessage;
                _timer = new Timer(_ => Observe(), null, Timeout.Infinite, Timeout.Infinite);
                _timer.Change(checkIntervalMs, Timeout.Infinite);
            }

            public ModalObservationPayload Snapshot()
            {
                lock (_gate) return _state.Copy();
            }

            public void Complete(object result, Exception error = null)
            {
                lock (_gate) { if (_state.terminal) return; }
                string resultJson = result == null ? "" : JsonUtility.ToJson(result);
                lock (_gate)
                {
                    if (_state.terminal) return;
                    _state.commandReturned = true;
                    _state.terminal = true;
                    _state.waitingForModalUi = false;
                    _state.state = error == null ? "command_returned" : "command_failed";
                    _state.error = error?.Message ?? "";
                    _failure = error;
                    _state.resultJson = resultJson;
                    StopTimerLocked();
                }
            }

            internal void EndObservation(string state, object result = null)
            {
                lock (_gate) { if (_state.terminal) return; }
                string resultJson = result == null ? "" : JsonUtility.ToJson(result);
                lock (_gate) EndObservationLocked(state, resultJson);
            }

            private void EndObservationLocked(string state, string resultJson = "")
            {
                if (_state.terminal) return;
                _state.terminal = true;
                _state.budgetElapsed = state == "observation_timed_out";
                _state.state = state;
                _state.nextAction = "Observation ended without confirming the command outcome. Inspect the exact target state; do not repeat the command automatically.";
                _state.resultJson = resultJson;
                StopTimerLocked();
            }

            public void RecoverGenericMenu()
            {
                lock (_gate)
                {
                    if (_state.terminal) return;
                    _forceEscape = true;
                    if (!_observing) _timer.Change(0, Timeout.Infinite);
                }
            }

            /// <summary>Returns the latest observation without starting native window IO.</summary>
            public bool HasActiveModal() { lock (_gate) return !_state.terminal && _state.waitingForModalUi; }

            private void Observe()
            {
                bool forceEscape;
                lock (_gate)
                {
                    if (_state.terminal || _observing) return;
                    _observing = true;
                    forceEscape = _forceEscape;
                    _forceEscape = false;
                }
                try
                {
                    // Native title reads may wait for the Editor thread. Never hold its state lock here.
                    var candidates = _scan();
                    var modal = candidates.Count == 1 ? candidates[0] : null;
                    string[] buttons = modal?.Buttons.Keys.OrderBy(value => value, StringComparer.Ordinal).ToArray() ?? Array.Empty<string>();
                    bool confirm = modal != null && MatchesExpectedModal(_expected, modal.Title, buttons);
                    bool escape = modal != null && _escapeMenu && modal.ClassName == "#32768";
                    bool owned = (confirm || escape) && _ownsModal(modal);
                    lock (_gate)
                    {
                        if (_state.terminal) return; // Complete/Dispose wins over late scans and ownership probes.
                        _state.budgetElapsed = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= _deadline;
                        _state.waitingForModalUi = candidates.Count > 0;
                        if (modal != null)
                        {
                            _state.modalWindowHandle = modal.Handle.ToInt64();
                            _state.title = modal.Title;
                            _state.modalClass = modal.ClassName;
                            _state.buttons = buttons;
                            _state.state = "waitingForModalUi";
                            if (!_state.actionAttempted && owned &&
                                (confirm && !_state.budgetElapsed || escape && (_state.budgetElapsed || forceEscape)))
                            {
                                _state.actionAttempted = true;
                                // Only nonblocking PostMessage is inside this lock, serialized with completion.
                                // All ownership/title reads above stay outside it.
                                _state.actionPosted = confirm && !_state.budgetElapsed
                                    ? _post(modal.Buttons[_expected.clickButton], 0x00F5, IntPtr.Zero, IntPtr.Zero)
                                    : _post(modal.Handle, 0x0100, new IntPtr(0x1B), IntPtr.Zero);
                            }
                        }
                        if (_state.budgetElapsed) EndObservationLocked("observation_timed_out");
                        else if (_state.actionAttempted && _escapeMenu) _observationEnded.TrySetResult(true);
                    }
                }
                catch (Exception ex)
                {
                    lock (_gate)
                    {
                        if (!_state.terminal) { _failure = ex; _state.error = ex.Message; EndObservationLocked("observation_failed"); }
                    }
                    Logger.ReportFailure("Modal", "弹窗观察失败，commandId=" + _state.commandId, ex, _state.commandId, terminal: true);
                }
                finally
                {
                    lock (_gate)
                    {
                        _observing = false;
                        if (!_state.terminal) _timer.Change(_forceEscape ? 0 : _state.checkIntervalMs, Timeout.Infinite);
                    }
                }
            }

            public void Dispose() => EndObservation("observation_stopped");

            private void StopTimerLocked()
            {
                _timer?.Dispose(); // Non-waiting disposal; an in-flight scan cannot publish after terminal.
                _timer = null;
                _observationEnded.TrySetResult(true);
            }
        }

        public static bool MatchesExpectedModal(ExpectedModalPayload expected, string title, string[] buttons) =>
            expected != null && !string.IsNullOrEmpty(expected.title) && expected.title == title &&
            expected.buttons != null && expected.buttons.Length > 0 && !string.IsNullOrEmpty(expected.clickButton) &&
            expected.buttons.Contains(expected.clickButton) &&
            expected.buttons.Distinct(StringComparer.Ordinal).Count() == expected.buttons.Length &&
            new HashSet<string>(expected.buttons, StringComparer.Ordinal).SetEquals(buttons ?? Array.Empty<string>());

        internal static bool IsEmptyExpectedModal(ExpectedModalPayload expected) =>
            expected != null && string.IsNullOrEmpty(expected.title) &&
            (expected.buttons == null || expected.buttons.Length == 0) && string.IsNullOrEmpty(expected.clickButton);

        internal static bool IsOwnerlessGenericMenuCandidate(string modalClass, string targetTitle,
            string ownerTitle, bool ownerless, bool overlapsTarget) =>
            modalClass == "#32768" && ownerless && overlapsTarget && !string.IsNullOrEmpty(targetTitle) &&
            string.Equals(ownerTitle, targetTitle, StringComparison.Ordinal);

        internal static string NormalizeNativeButtonLabel(string value)
        {
            if (string.IsNullOrEmpty(value) || value.IndexOf('&') < 0) return value ?? "";
            var normalized = new StringBuilder(value.Length);
            for (int index = 0; index < value.Length; index++)
            {
                if (value[index] != '&')
                {
                    normalized.Append(value[index]);
                    continue;
                }
                if (index + 1 < value.Length && value[index + 1] == '&')
                {
                    normalized.Append('&');
                    index++;
                }
            }
            return normalized.ToString();
        }

        public static Watch Arm(string commandId, EditorWindow target = null, ExpectedModalPayload expected = null,
            bool escapeGenericMenu = false, int budgetMs = 0)
        {
            // Preferences are read on the main thread when this observation starts.
            budgetMs = budgetMs > 0 ? budgetMs : UPilotTimingSettings.WindowObservationTimeoutMs;
            int checkIntervalMs = UPilotTimingSettings.ModalCheckIntervalMs;
            IntPtr owner = IntPtr.Zero;
            string targetId = "";
            string targetTitle = "";
            if (target != null)
            {
                targetId = UPilotEntityIds.ToWireId(target).ToString();
                targetTitle = target.titleContent?.text ?? "";
                UPilotWindowDiagnostics.TryGetMappedWindowHandle(target, false, out owner, out _);
            }
            else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                var foreground = GetForegroundWindow();
                GetWindowThreadProcessId(foreground, out uint pid);
                int currentPid = Process.GetCurrentProcess().Id;
                if (pid == (uint)currentPid) owner = OwnerRoot(foreground);
                if (owner == IntPtr.Zero) owner = FindUniqueUnityRootWindow(currentPid);
            }
            lock (Gate)
            {
                if (Watches.TryGetValue(commandId, out var existing) && !existing.Snapshot().terminal)
                    throw new InvalidOperationException("MODAL_COMMAND_ALREADY_OBSERVED: query the original commandId.");
                foreach (var key in Watches.Where(pair => pair.Value.Snapshot().terminal).Select(pair => pair.Key).Take(Math.Max(0, Watches.Count - Capacity + 1)).ToArray())
                    Watches.Remove(key);
                if (Watches.Count >= Capacity)
                    throw new InvalidOperationException("MODAL_OBSERVER_CAPACITY: resolve pending commands before starting another.");
                var watch = new Watch(commandId, owner, targetId, targetTitle, expected, escapeGenericMenu, budgetMs, checkIntervalMs);
                Watches[commandId] = watch;
                return watch;
            }
        }

        public static ModalObservationPayload Get(string commandId)
        {
            lock (Gate) return Watches.TryGetValue(commandId ?? "", out var watch) ? watch.Snapshot() : null;
        }

        public static async Task<object> RunAsync<T>(UPilotBridge bridge, string commandId, Func<T> action,
            ExpectedModalPayload expected = null, bool escapeGenericMenu = false, Func<EditorWindow> target = null)
        {
            long responseDeadline = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 5200;
            int startClaim = 0;
            if (IsEmptyExpectedModal(expected)) expected = null;
            if (expected != null && !MatchesExpectedModal(expected, expected.title, expected.buttons))
                throw new ArgumentException("expectedModal requires an exact title, distinct button whitelist and one clickButton.");
            var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = new TaskCompletionSource<Watch>(TaskCreationOptions.RunContinuationsAsynchronously);
            bridge.EnqueueTracked(commandId, () =>
            {
                if (Interlocked.CompareExchange(ref startClaim, 1, 0) != 0) return;
                Watch watch = null;
                try
                {
                    watch = Arm(commandId, target?.Invoke(), expected, escapeGenericMenu);
                    started.TrySetResult(watch);
                    var result = action();
                    if (escapeGenericMenu)
                        _ = CompleteAfterGenericMenuRecoveryAsync(watch, result, completion);
                    else
                    {
                        watch.Complete(result);
                        completion.TrySetResult(result);
                    }
                }
                catch (Exception ex) { watch?.Complete(null, ex); completion.TrySetException(ex); }
            });
            int remaining = (int)Math.Max(0, responseDeadline - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await Task.WhenAny(completion.Task, started.Task, Task.Delay(remaining)).ConfigureAwait(false);
            if (completion.Task.IsCompleted) return await completion.Task.ConfigureAwait(false);
            if (!started.Task.IsCompleted)
            {
                bool prevented = Interlocked.CompareExchange(ref startClaim, 2, 0) == 0;
                return new ModalObservationPayload
                {
                    commandId = commandId, terminal = prevented,
                    state = prevented ? "command_not_started" : "command_pending",
                    budgetElapsed = prevented,
                    nextAction = "Inspect the original command and exact target state; do not repeat the command automatically.",
                };
            }
            var activeWatch = await started.Task.ConfigureAwait(false);
            var frozen = activeWatch.Snapshot();
            remaining = (int)Math.Max(0, responseDeadline - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            int responseWaitMs = Math.Min(remaining, frozen.observationTimeoutMs + 2 * frozen.checkIntervalMs);
            await Task.WhenAny(completion.Task, activeWatch.ObservationEnded, Task.Delay(responseWaitMs)).ConfigureAwait(false);
            if (completion.Task.IsCompleted) return await completion.Task.ConfigureAwait(false);
            var observed = activeWatch.Snapshot();
            if (observed.commandReturned) return await completion.Task.ConfigureAwait(false);
            return observed;
        }

        private static async Task CompleteAfterGenericMenuRecoveryAsync<T>(
            Watch watch, T result, TaskCompletionSource<T> completion)
        {
            try
            {
                await watch.ObservationEnded.ConfigureAwait(false);
                var state = watch.Snapshot();
                var error = string.IsNullOrEmpty(state.error) ? null : new InvalidOperationException(state.error);
                watch.Complete(result, error);
                if (error == null) completion.TrySetResult(result);
                else completion.TrySetException(error);
            }
            catch (Exception ex)
            {
                watch.Complete(null, ex);
                completion.TrySetException(ex);
            }
        }

        internal sealed class ModalWindow
        {
            public IntPtr Handle;
            public string Title;
            public string ClassName;
            public readonly Dictionary<string, IntPtr> Buttons = new Dictionary<string, IntPtr>(StringComparer.Ordinal);
        }

        private static List<ModalWindow> FindModals(int pid, IntPtr owner, string targetTitle, string unsavedTitle)
        {
            var result = new List<ModalWindow>();
            if (owner == IntPtr.Zero) return result;
            EnumWindows((handle, _) =>
            {
                if (handle == owner || !IsWindowVisible(handle)) return true;
                GetWindowThreadProcessId(handle, out uint actualPid);
                if (actualPid != (uint)pid) return true;
                string className = WindowText(handle, true);
                if (className != "#32770" && className != "#32768") return true;
                if (!OwnedModal(handle, pid, owner, targetTitle, unsavedTitle)) return true;
                var modal = new ModalWindow { Handle = handle, Title = WindowText(handle, false), ClassName = className };
                bool duplicate = false;
                EnumChildWindows(handle, (child, __) =>
                {
                    if (WindowText(child, true) != "Button" || !IsWindowVisible(child)) return true;
                    string text = NormalizeNativeButtonLabel(WindowText(child, false));
                    if (modal.Buttons.ContainsKey(text)) duplicate = true;
                    else modal.Buttons[text] = child;
                    return true;
                }, IntPtr.Zero);
                if (duplicate) modal.Buttons.Clear();
                result.Add(modal);
                return true;
            }, IntPtr.Zero);
            return result;
        }

        private static bool OwnedModal(IntPtr handle, int pid, IntPtr owner, string targetTitle, string unsavedTitle)
        {
            if (owner == IntPtr.Zero || handle == owner || !IsWindowVisible(handle) || !IsWindow(owner)) return false;
            GetWindowThreadProcessId(handle, out uint actual);
            GetWindowThreadProcessId(owner, out uint ownerPid);
            if (actual != (uint)pid || ownerPid != (uint)pid) return false;
            if (WindowText(handle, true) == "#32768" && IsOwnerlessGenericMenuCandidate("#32768", targetTitle, WindowText(owner, false),
                    GetWindow(handle, 4) == IntPtr.Zero, WindowsOverlap(handle, owner))) return true;
            int depth = 0;
            for (IntPtr parent = GetWindow(handle, 4); parent != IntPtr.Zero && depth++ < 16; parent = GetWindow(parent, 4))
                if (parent == owner) return true;
            if (string.IsNullOrEmpty(targetTitle) || !string.Equals(
                    WindowText(handle, false), unsavedTitle,
                    StringComparison.Ordinal)) return false;
            IntPtr modalRoot = OwnerRoot(handle);
            IntPtr targetRoot = OwnerRoot(owner);
            return modalRoot != IntPtr.Zero && modalRoot == targetRoot;
        }

        private static IntPtr OwnerRoot(IntPtr handle)
        {
            IntPtr root = handle;
            for (int depth = 0; root != IntPtr.Zero && depth < 16; depth++)
            {
                IntPtr next = GetWindow(root, 4);
                if (next == IntPtr.Zero) return root;
                root = next;
            }
            return IntPtr.Zero;
        }

        private static IntPtr FindUniqueUnityRootWindow(int pid)
        {
            IntPtr match = IntPtr.Zero;
            int count = 0;
            EnumWindows((handle, _) =>
            {
                GetWindowThreadProcessId(handle, out uint actualPid);
                if (actualPid != (uint)pid || !IsWindowVisible(handle) || GetWindow(handle, 4) != IntPtr.Zero ||
                    !string.Equals(WindowText(handle, true), "UnityContainerWndClass", StringComparison.Ordinal)) return true;
                match = handle;
                count++;
                return true;
            }, IntPtr.Zero);
            return count == 1 ? match : IntPtr.Zero;
        }

        private static bool WindowsOverlap(IntPtr first, IntPtr second)
        {
            return GetWindowRect(first, out var a) && GetWindowRect(second, out var b) &&
                   a.left < b.right && a.right > b.left && a.top < b.bottom && a.bottom > b.top;
        }

        private static string WindowText(IntPtr handle, bool className)
        {
            var buffer = new StringBuilder(512);
            if (className) GetClassName(handle, buffer, buffer.Capacity);
            else SendMessageTimeout(handle, 0x000D, new IntPtr(buffer.Capacity), buffer, 0x0002, 100, out _);
            return buffer.ToString();
        }

        private delegate bool EnumProc(IntPtr handle, IntPtr parameter);
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int left, top, right, bottom; }
        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr handle, EnumProc callback, IntPtr parameter);
        [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr handle, uint command);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle);
        [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder text, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr SendMessageTimeout(IntPtr handle, uint message, IntPtr wParam, StringBuilder text, uint flags, uint timeout, out IntPtr result);
        [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);
    }
}
