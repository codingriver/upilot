using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Finite native calls for one accepted Step; the original executor commits every call.</summary>
    public sealed class FlowImguiActionBinding
    {
        private sealed class Call
        {
            internal string Kind;
            internal Action<Action> Native;
            internal Event Event;
            internal string BeforeText, AfterText;
            internal bool OpensWindowsPopup;
        }
        [Serializable] private sealed class Receipt
        {
            public string contract = "upilot.flow.imgui-native-receipt/1", driver = "imgui-native", action, value, evidence;
            public string captureBackend, snapshotEventType;
            public int completedCalls, nativeEventReceipts, targetIndex = -1, snapshotEntryCount, focusRecoveryAttempts, replayedInputEvents;
            public SnapshotEntry[] snapshotEntries;
            public long snapshotRevision;
            public bool readbackVerified, mutationUnverified, captureReleaseVerified;
        }
        [Serializable] private sealed class SnapshotEntry
        { public int index; public string type, text, api; public Rect rect; }
        private readonly EditorWindow _window;
        private readonly VisualElement _root;
        private readonly FlowImguiActionRequest _request;
        private readonly Action _credentials;
        private readonly List<Call> _calls = new();
        private readonly HashSet<string> _tickets = new(StringComparer.Ordinal);
        private readonly List<string> _nativeReceipts = new();
        private FlowImguiNativeCapture _capture;
        private FlowImguiNativeEntry _target;
        private FlowImguiNativeSnapshot _latest;
        private long _minimumRevision;
        private int _next, _eventReceipts, _focusedControl, _activations, _valueChanges;
        private bool _requested, _prepared, _faulted, _readbackRequested, _disposed, _activated, _consumed, _keyConsumed;
        private string _expectedText;
        private FlowFocusBudget _focusBudget;
        private int _focusRecoveryAttempts => _focusBudget?.RecoveryAttempts ?? 0;
        private FlowFocusBudget FocusBudget => _focusBudget ??= new FlowFocusBudget(
            UPilotFocusController.ImguiTargetKey(_window, _target.WindowRect, _target.Type));
        private int _replayedInputEvents;
        private bool _textCleared;
        private bool _needsFocusRecovery;
        private string _lastNativeValue;
        private int _expectedOption = -1;
        private FieldInfo _optionField;
#if UNITY_EDITOR_WIN
        private FlowImguiWindowsPopup _windowsPopup;
#endif
        public VisualElement Root => _root;
        public string DriverName => "imgui-native";
        public string NextKind => _capture == null ? "capture.install" : !_requested ? "capture.repaint" : !_prepared ? "observe"
            : _needsFocusRecovery ? "focus.recover" : _next < _calls.Count ? _calls[_next].Kind : !ReadbackVerified && !_readbackRequested ? "readback.repaint" : "observe";
        public bool ReadyForNext => !_disposed && !_faulted;
        public bool Dispatched { get; private set; }
        public bool ReadbackVerified { get; private set; }
        public bool MutationUnverified => Dispatched && !ReadbackVerified;
        public bool CaptureReleaseVerified => _capture == null || _capture.ReleaseVerified;
        public int CompletedCalls { get; private set; }
        public string ObservedValue { get; private set; }
        public string BagKey => _request.BagKey;
        public bool PublishesValue => _request.Action == "imgui_read_value";
        public string ReceiptJson => JsonUtility.ToJson(new Receipt {
            action = _request.Action, completedCalls = CompletedCalls, nativeEventReceipts = _eventReceipts, focusRecoveryAttempts = _focusRecoveryAttempts,
            replayedInputEvents = _replayedInputEvents,
            snapshotRevision = _latest?.Revision ?? 0, targetIndex = _target?.Index ?? -1, value = ObservedValue,
            captureBackend = _capture == null ? "" : "MonoHook", snapshotEventType = _latest?.EventType.ToString() ?? "",
            snapshotEntryCount = _latest?.Entries.Count ?? 0,
            snapshotEntries = _latest?.Entries.Select(entry => new SnapshotEntry {
                index = entry.Index, type = entry.Type, text = entry.Text, api = entry.Api, rect = entry.WindowRect }).ToArray() ?? Array.Empty<SnapshotEntry>(),
            readbackVerified = ReadbackVerified, mutationUnverified = MutationUnverified,
            captureReleaseVerified = CaptureReleaseVerified, evidence = string.Join(";", _nativeReceipts)
        });
        private FlowImguiActionBinding(EditorWindow window, VisualElement root, FlowImguiActionRequest request, Action credentials)
        { _window = window; _root = root; _request = request; _credentials = credentials; }
        public static FlowImguiActionBinding Create(EditorWindow exactWindow, VisualElement exactRoot,
            string action, string argumentsJson, Action exactCredentialGuard)
        {
            if (exactWindow == null || exactRoot == null || exactCredentialGuard == null) throw new ArgumentNullException("exact native credentials");
            exactCredentialGuard();
            if (!ReferenceEquals(exactWindow.rootVisualElement, exactRoot) || exactRoot.panel == null)
                throw new InvalidOperationException("FLOW_IMGUI_EXACT_HOST_ROOT_MISMATCH");
            // Creating a binding is read-only; physical hooks are installed by a committed phase only.
            return new FlowImguiActionBinding(exactWindow, exactRoot, FlowImguiActionRequest.Parse(action, argumentsJson), exactCredentialGuard);
        }
        private void Check(Action guard)
        {
            if (_disposed || guard == null) throw new InvalidOperationException("FLOW_IMGUI_BINDING_DISPOSED_OR_GUARD_MISSING");
            guard(); _credentials();
            if (_window == null || !ReferenceEquals(_window.rootVisualElement, _root) || _root.panel == null)
                throw new InvalidOperationException("FLOW_IMGUI_ORIGINAL_HOST_REPLACED");
            if (_capture?.ObservationFailed == true) throw new InvalidOperationException("FLOW_IMGUI_NATIVE_OBSERVATION_FAILED");
        }
        public void DispatchOnce(string kind, string originalTicketId, Action guard, long deadlineUtcMs = 0)
        {
            if (_faulted || !ReadyForNext || kind != NextKind || kind == "observe" || string.IsNullOrEmpty(originalTicketId) || !_tickets.Add(originalTicketId))
            { _faulted = true; throw new InvalidOperationException("FLOW_IMGUI_ORIGINAL_PHASE_REPLAY_OR_SEQUENCE"); }
            _faulted = true; // Consume before physical hooks, window callbacks, events or a field write.
            Check(guard);
            if (kind == "capture.install") _capture = FlowImguiNativeCapture.Acquire(_window, capture => _capture = capture, () => Check(guard));
            else if (kind == "focus.recover")
            {
                EnsureKeyboardFocus(guard); _needsFocusRecovery = false; _readbackRequested = false;
            }
            else if (kind == "capture.repaint" || kind == "readback.repaint")
            {
                _minimumRevision = _capture.Latest?.Revision ?? 0;
                _window.Repaint();
                if (kind == "capture.repaint") _requested = true; else _readbackRequested = true;
            }
            else
            {
                var call = _calls[_next]; RequireFrozenTarget();
                Dispatched = true;
                if (call.Event != null)
                {
                    if (call.BeforeText != null && FrozenTarget(_capture.Latest).Value != call.BeforeText)
                        throw new InvalidOperationException("FLOW_IMGUI_FOCUS_BUFFER_CHANGED");
                    while (true)
                    {
                    if (call.Event.type == EventType.KeyDown || call.Event.type == EventType.KeyUp) EnsureKeyboardFocus(guard);
                    long before = _capture.Latest?.Revision ?? 0;
                    string signature = FlowImguiNativeCapture.Signature(call.Event);
                    // Preserve the frozen event even when OnGUI consumes its dispatched copy.
                    bool accepted;
#if UNITY_EDITOR_WIN
                    if (call.OpensWindowsPopup)
                    {
                        _windowsPopup = new FlowImguiWindowsPopup(_window, _expectedOption, _target.Options.Count, deadlineUtcMs);
                        try { accepted = _window.SendEvent(new Event(call.Event)); }
                        catch { _windowsPopup.Dispose(); throw; }
                    }
                    else
#endif
                    accepted = _window.SendEvent(new Event(call.Event));
                    Check(guard);
                    var actual = _capture.Latest;
                    if (actual == null || actual.Revision <= before || !ReferenceEquals(actual.Window, _window) || actual.EventSignature != signature)
                        throw new InvalidOperationException("FLOW_IMGUI_NATIVE_EVENT_RECEIPT_UNVERIFIED");
                    _latest = actual; _eventReceipts++;
                    var target = FrozenTarget(actual);
                    _nativeReceipts.Add(originalTicketId + ":" + actual.Revision.ToString(CultureInfo.InvariantCulture) + ":" + call.Event.rawType
                        + ":accepted=" + accepted + ":consumed=" + actual.Consumed);
                    if (call.AfterText != null && target.Value != call.AfterText)
                    {
                        bool lostFocus = !UPilotDesktopFocus.HasFocus(_window)
                            || _focusedControl == 0 || actual.KeyboardControl != _focusedControl;
                        if (call.BeforeText != call.AfterText && target.Value == call.BeforeText && lostFocus)
                        {
                            EnsureKeyboardFocus(guard); // Same three-recovery budget, never a new event plan.
                            _replayedInputEvents++;
                            continue;
                        }
                        throw new InvalidOperationException("FLOW_IMGUI_TEXT_EFFECT_UNVERIFIED key=" + call.Event.keyCode
                            + " expectedLength=" + call.AfterText.Length + " actualLength=" + target.Value?.Length
                            + " beforeLength=" + call.BeforeText?.Length + " lostFocus=" + lostFocus);
                    }
                    _activated |= target.Activated;
                    if (target.Activated) _activations++;
                    if (target.Value != _lastNativeValue) { _valueChanges++; _lastNativeValue = target.Value; }
                    _consumed |= actual.Consumed;
                    if (call.Event.rawType == EventType.KeyDown) _keyConsumed |= actual.Consumed;
                    if (_request.Action == "imgui_type" && _request.Replace && call.Event.keyCode == KeyCode.Backspace && call.Event.rawType == EventType.KeyDown) _textCleared = true;
                    if (target.AssignedKeyboardControl != 0 && target.AssignedKeyboardControl == actual.KeyboardControl)
                        _focusedControl = target.AssignedKeyboardControl;
                    break;
                    }
                }
                else call.Native(() => Check(guard));
                Check(guard); _next++;
            }
            Check(guard); CompletedCalls++; _faulted = false;
        }
        public bool Observe(Action guard)
        {
            if (_faulted) throw new InvalidOperationException("FLOW_IMGUI_ORIGINAL_CALL_FAILED");
            Check(guard);
            var snapshot = _capture?.LatestRepaint;
            if (snapshot == null || snapshot.Revision <= _minimumRevision || snapshot.EventType != EventType.Repaint) return false;
            if (!ReferenceEquals(snapshot.Window, _window)) throw new InvalidOperationException("FLOW_IMGUI_SNAPSHOT_HOST_CHANGED");
            _latest = snapshot;
            if (!_prepared)
            {
                var entry = _request.Find(snapshot);
                if (entry == null) return false;
                if (entry.WindowRect.width <= 0 || entry.WindowRect.height <= 0) throw new InvalidOperationException("FLOW_IMGUI_TARGET_RECT_INVALID");
                _target = entry;
                _lastNativeValue = entry.Value;
                if (ReadOnly()) { VerifyReadOnly(entry); ReadbackVerified = true; return true; }
                BuildCalls(entry); _prepared = true; return false;
            }
            if (_next != _calls.Count || !_readbackRequested) return false;
            var readback = FrozenTarget(snapshot);
            switch (_request.Action)
            {
                case "imgui_type":
                    if (readback.Value != _expectedText) return false;
                    if (!UPilotDesktopFocus.HasFocus(_window) || _focusedControl == 0 || snapshot.KeyboardControl != _focusedControl)
                    { _needsFocusRecovery = true; return false; }
                    break;
                case "imgui_select_option":
#if UNITY_EDITOR_WIN
                    if (_windowsPopup != null)
                    {
                        if (!_windowsPopup.TryReadDispatch(out string receipt)) return false;
                        if (!_nativeReceipts.Contains(receipt)) _nativeReceipts.Add(receipt);
                    }
#endif
                    if (readback.SelectedIndex != _expectedOption || (_optionField != null && (int)_optionField.GetValue(_window) != _expectedOption)) return false;
                    break;
                case "imgui_focus":
                    if (!UPilotDesktopFocus.HasFocus(_window) || _focusedControl == 0 || snapshot.KeyboardControl != _focusedControl)
                    { _needsFocusRecovery = true; return false; }
                    break;
                case "imgui_click": case "imgui_double_click":
                    int count = _request.Action == "imgui_double_click" ? 2 : 1;
                    if (readback.Type == "button" ? _activations < count : readback.Type == "toggle" ? _valueChanges < count : !_consumed) return false;
                    break;
                case "imgui_press_key": case "imgui_press_key_combination":
                    if (!_keyConsumed) return false;
                    break;
                case "imgui_right_click": case "imgui_scroll":
                    if (!_consumed) return false;
                    break;
                case "imgui_hover": if (_eventReceipts == 0) return false; break;
                default: throw new InvalidOperationException("FLOW_IMGUI_READBACK_ACTION_UNKNOWN");
            }
            Check(guard); ObservedValue = readback.Value; ReadbackVerified = true; return true;
        }
        private bool ReadOnly() => _request.Action is "imgui_read_value" or "imgui_assert_text" or "imgui_assert_visible" or "imgui_assert_value" or "imgui_wait";
        private void VerifyReadOnly(FlowImguiNativeEntry entry)
        {
            if (_request.Action == "imgui_assert_text" && entry.Text != _request.Text) throw new InvalidOperationException("FLOW_IMGUI_ASSERT_TEXT_FAILED");
            if (_request.Action == "imgui_assert_value" && !string.Equals(entry.Value, _request.Expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("FLOW_IMGUI_ASSERT_VALUE_FAILED");
            ObservedValue = entry.Value;
        }
        private FlowImguiNativeEntry FrozenTarget(FlowImguiNativeSnapshot snapshot)
        {
            if (_target == null || snapshot.Entries.Count <= _target.Index) throw new InvalidOperationException("FLOW_IMGUI_ORIGINAL_CONTROL_MISSING");
            var target = snapshot.Entries[_target.Index];
            if (target.Type != _target.Type || target.Api != _target.Api || target.ControlId != _target.ControlId || target.WindowRect != _target.WindowRect)
                throw new InvalidOperationException("FLOW_IMGUI_ORIGINAL_CONTROL_LAYOUT_CHANGED");
            return target;
        }
        public Rect? ReadTargetRect()
        {
            var snapshot = _capture?.LatestRepaint;
            if (_target == null || snapshot == null || snapshot.Window != _window || snapshot.Entries.Count <= _target.Index) return null;
            var current = snapshot.Entries[_target.Index];
            return current.ControlId == _target.ControlId && current.Api == _target.Api && current.Type == _target.Type &&
                current.WindowRect == _target.WindowRect ? current.WindowRect : (Rect?)null;
        }

        private void RequireFrozenTarget()
        {
            if (_capture.LatestRepaint == null || !ReferenceEquals(_capture.LatestRepaint.Window, _window)) throw new InvalidOperationException("FLOW_IMGUI_ORIGINAL_SNAPSHOT_MISSING");
            FrozenTarget(_capture.LatestRepaint);
        }
        private void AddNative(string name, Action native) => AddNative(name, _ => native());
        private void AddNative(string name, Action<Action> native) => _calls.Add(new Call { Kind = "native." + name + "." + _calls.Count, Native = native });
        private void AddEvent(Event value) => _calls.Add(new Call { Kind = "event." + value.type + "." + _calls.Count, Event = value });
        private void Key(KeyCode key, EventType type, EventModifiers modifiers = EventModifiers.None) => AddEvent(new Event { type = type, keyCode = key, modifiers = modifiers });
        private static Vector2 PointerPoint(Rect rect)
        {
            var center = rect.center;
            // HostView can quantize SendEvent coordinates. Prefer a whole point inside
            // the frozen rectangle so the original event and its OnGUI receipt agree.
            var whole = new Vector2(Mathf.Round(center.x), Mathf.Round(center.y));
            return rect.Contains(whole) ? whole : center;
        }
        private void Mouse(EventType type, int button = 0, int count = 1) => AddEvent(new Event { type = type,
            mousePosition = PointerPoint(_target.WindowRect), button = button, clickCount = count });
        private void Click(int button = 0, int count = 1) { Mouse(EventType.MouseDown, button, count); Mouse(EventType.MouseUp, button, count); }
        private void BuildCalls(FlowImguiNativeEntry entry)
        {
            string textBuffer = entry.Value;
            void TextEvent(Event value, string after)
            {
                AddEvent(value); _calls[_calls.Count - 1].BeforeText = textBuffer;
                _calls[_calls.Count - 1].AfterText = after; textBuffer = after;
            }
            if (_request.Action == "imgui_select_option")
            {
                if (entry.Type != "dropdown" || entry.Options.Count == 0) throw new NotSupportedException("FLOW_IMGUI_REAL_POPUP_OPTIONS_REQUIRED");
                _expectedOption = _request.OptionIndex;
                if (_expectedOption < 0)
                {
                    var indices = entry.Options.Select((value, index) => (value, index)).Where(v => v.value == _request.OptionText).Select(v => v.index).ToArray();
                    if (indices.Length != 1) throw new InvalidOperationException("FLOW_IMGUI_OPTION_NOT_UNIQUE");
                    _expectedOption = indices[0];
                }
                if (_expectedOption >= entry.Options.Count) throw new FormatException("FLOW_IMGUI_OPTION_OUT_OF_RANGE");
                if (!string.IsNullOrEmpty(_request.FieldName))
                {
                    for (var type = _window.GetType(); type != null && typeof(EditorWindow).IsAssignableFrom(type); type = type.BaseType)
                    {
                        _optionField = type.GetField(_request.FieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
                        if (_optionField != null) break;
                    }
                    if (_optionField == null || _optionField.FieldType != typeof(int) || _optionField.IsInitOnly || _optionField.IsLiteral
                        || (int)_optionField.GetValue(_window) != entry.SelectedIndex)
                        throw new NotSupportedException("FLOW_IMGUI_EXACT_MUTABLE_INT_FIELD_REQUIRED");
                    AddNative("explicit-popup-field", () => _optionField.SetValue(_window, _expectedOption)); return;
                }
            }
            if (_request.Action is "imgui_type" or "imgui_focus" or "imgui_press_key" or "imgui_press_key_combination" or "imgui_select_option")
                AddNative("focus-exact-window", EnsureWindowFocus);
            switch (_request.Action)
            {
                case "imgui_click": Click(); break;
                case "imgui_double_click": Click(); Click(count: 2); break;
                case "imgui_right_click": Click(1); break;
                case "imgui_hover": Mouse(EventType.MouseMove); break;
                case "imgui_focus": Click(); break;
                case "imgui_scroll": AddEvent(new Event { type = EventType.ScrollWheel, mousePosition = PointerPoint(entry.WindowRect),
                    delta = new Vector2(0, _request.Delta / 120f) }); break;
                case "imgui_type":
                    if (entry.Type != "textfield" && entry.Type != "textarea") throw new NotSupportedException("FLOW_IMGUI_REAL_TEXT_CONTROL_REQUIRED");
                    Click();
                    _expectedText = (_request.Replace ? "" : entry.Value) + _request.Text;
                    _textCleared = textBuffer.Length == 0;
                    if (_request.Replace && !_textCleared)
                    {
                        var selectModifier = Application.platform == RuntimePlatform.OSXEditor ? EventModifiers.Command : EventModifiers.Control;
                        Key(KeyCode.A, EventType.KeyDown, selectModifier); Key(KeyCode.A, EventType.KeyUp, selectModifier);
                        TextEvent(new Event { type = EventType.KeyDown, keyCode = KeyCode.Backspace,
                            character = '\b', modifiers = EventModifiers.FunctionKey }, "");
                        Key(KeyCode.Backspace, EventType.KeyUp, EventModifiers.FunctionKey);
                    }
                    else if (!_request.Replace) { Key(KeyCode.End, EventType.KeyDown); Key(KeyCode.End, EventType.KeyUp); }
                    foreach (char character in _request.Text) TextEvent(new Event { type = EventType.KeyDown, character = character }, textBuffer + character);
                    break;
                case "imgui_select_option":
#if UNITY_EDITOR_WIN
                    // EditorGUI.Popup opens the desktop menu on the mouse-down event.
                    Mouse(EventType.MouseDown);
                    _calls[_calls.Count - 1].OpensWindowsPopup = true;
#else
                    Click(); Key(KeyCode.Home, EventType.KeyDown); Key(KeyCode.Home, EventType.KeyUp);
                    for (int i = 0; i < _expectedOption; i++) { Key(KeyCode.DownArrow, EventType.KeyDown); Key(KeyCode.DownArrow, EventType.KeyUp); }
                    Key(KeyCode.Return, EventType.KeyDown); Key(KeyCode.Return, EventType.KeyUp);
#endif
                    break;
                case "imgui_press_key": case "imgui_press_key_combination":
                    Click();
                    foreach (var key in _request.Keys) Key(key, EventType.KeyDown, _request.Modifiers);
                    foreach (var key in _request.Keys.Reverse()) Key(key, EventType.KeyUp, _request.Modifiers);
                    break;
                default: throw new InvalidOperationException("FLOW_IMGUI_MUTATING_ACTION_UNKNOWN");
            }
        }
        private void ConsumeFocusRecovery()
        {
            FocusBudget.BeforeAcquire("FLOW_IMGUI_FOCUS_RETRY_LIMIT_EXCEEDED");
            FlowStepDiagnostics.Capture().Warning($"[UPilot Flow] IMGUI focus recovery {_focusRecoveryAttempts}/3; input contents omitted.");
        }
        private void EnsureWindowFocus(Action guard)
        {
            while (!UPilotDesktopFocus.HasFocus(_window))
            {
                Check(guard);
                ConsumeFocusRecovery();
                UPilotDesktopFocus.Ensure(_window, () => Check(guard)); Check(guard);
            }
            FocusBudget.ObserveFocused();
        }
        private void EnsureKeyboardFocus(Action guard)
        {
            Check(guard);
            bool ControlFocused() => _focusedControl != 0 && _capture.Latest?.KeyboardControl == _focusedControl;
            if (UPilotDesktopFocus.HasFocus(_window) && ControlFocused()) { FocusBudget.ObserveFocused(); return; }
            while (!UPilotDesktopFocus.HasFocus(_window) || !ControlFocused())
            {
                Check(guard);
                ConsumeFocusRecovery();
                UPilotDesktopFocus.Ensure(_window, () => Check(guard));
                if (ControlFocused() && UPilotDesktopFocus.HasFocus(_window)) return;
                // Re-click only a frozen text editor. Never re-click a button, toggle or popup to recover a command.
                if (_target.Type != "textfield" && _target.Type != "textarea")
                    throw new InvalidOperationException("FLOW_IMGUI_FOCUS_REPLAY_UNSAFE");
                if (FrozenTarget(_capture.Latest).Value != _lastNativeValue)
                    throw new InvalidOperationException("FLOW_IMGUI_FOCUS_BUFFER_CHANGED");
                void Send(Event value)
                {
                    Check(guard); long revision = _capture.Latest.Revision;
                    string signature = FlowImguiNativeCapture.Signature(value); _window.SendEvent(value); Check(guard);
                    var actual = _capture.Latest;
                    if (actual.Revision <= revision || actual.EventSignature != signature)
                        throw new InvalidOperationException("FLOW_IMGUI_FOCUS_RECOVERY_RECEIPT_UNVERIFIED");
                    var target = FrozenTarget(actual);
                    if (target.Value != _lastNativeValue) throw new InvalidOperationException("FLOW_IMGUI_FOCUS_BUFFER_CHANGED");
                    if (target.AssignedKeyboardControl != 0 && actual.KeyboardControl == target.AssignedKeyboardControl)
                        _focusedControl = target.AssignedKeyboardControl;
                    _nativeReceipts.Add("focus-recovery-" + _focusRecoveryAttempts + ":" + value.rawType);
                }
                var point = PointerPoint(_target.WindowRect);
                Send(new Event { type = EventType.MouseDown, mousePosition = point, button = 0, clickCount = 1 });
                Send(new Event { type = EventType.MouseUp, mousePosition = point, button = 0, clickCount = 1 });
                if (!ControlFocused()) continue;
                // The input contract is replace-all or append-at-end. Restore only that known selection.
                if (_request.Action == "imgui_type")
                {
                    bool selectAll = _request.Replace && !_textCleared;
                    var modifiers = selectAll ? (Application.platform == RuntimePlatform.OSXEditor ? EventModifiers.Command : EventModifiers.Control) : EventModifiers.None;
                    var key = selectAll ? KeyCode.A : KeyCode.End;
                    Send(new Event { type = EventType.KeyDown, keyCode = key, modifiers = modifiers });
                    Send(new Event { type = EventType.KeyUp, keyCode = key, modifiers = modifiers });
                }
            }
        }
        public void ReleaseCapture(Action checkOriginalCleanup)
        {
            _disposed = true;
#if UNITY_EDITOR_WIN
            _windowsPopup?.Dispose();
#endif
            // Technical observation hooks only. Never send a release/up/key/menu event or restore business state here.
            _capture?.Release(checkOriginalCleanup);
        }
    }
}
