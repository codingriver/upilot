using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.LowLevel;
using UnityEngine.UIElements;
using NativeInput = UnityEngine.InputSystem.InputSystem;

namespace CodingRiver.UPilot.Flow.Providers.InputSystem
{
    public sealed partial class InputSystemNativeFixture
    {
        public void RequireReady(string uiFactsJson) => RequireDevices(CellFor(FlowJsonCodec.ParseObject(uiFactsJson)));
        public IFlowNativeActionBinding<VisualElement> BindReadyAction(VisualElement root, string uiFactsJson,
            string action, string argumentsJson, Action originalCredentials)
        {
            originalCredentials();
            var cell = CellFor(FlowJsonCodec.ParseObject(uiFactsJson)); RequireDevices(cell);
            if (cell.PendingOwner != null || cell.PendingUpdateFailed) throw new InvalidOperationException("FLOW_INPUT_PENDING_EFFECT_UNVERIFIED");
            if (action != "type_text" && action != "press_key" && action != "press_key_combination")
                throw new NotSupportedException("FLOW_INPUT_KEYBOARD_ACTION_REQUIRED");
            var envelope = FlowJsonCodec.ParseObject(argumentsJson);
            Fields(envelope, "contract", "actionKey", "displayName", "parameters");
            if (Text(envelope, "contract") != "upilot.flow.ui-action/1" || Text(envelope, "actionKey") != "flow.ui.action/" + action)
                throw new FormatException("FLOW_INPUT_ACTION_CONTRACT_INVALID");
            var parameters = Field(envelope, "parameters"); Fields(parameters, FlowUiExtendedActionRequest.Fields(action));
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in parameters.Elements())
            {
                if ((string)field.Attribute("type") != "string") throw new FormatException("FLOW_INPUT_STRING_ARGUMENT_REQUIRED");
                values.Add(FlowJsonSchema.Name(field), field.Value);
            }
            var request = new FlowUiExtendedActionRequest(action, values);
            if (request.Get("driver") != "input-system") throw new InvalidOperationException("FLOW_INPUT_DRIVER_MISMATCH");
            var rootBinding = new FlowUiRootBinding(root);
            var target = request.Selector != null ? FlowUiSelector.Unique(request.Selector.Find(rootBinding))
                : root.panel.focusController?.focusedElement as VisualElement ?? root;
            void Credentials() { originalCredentials(); RequireDevices(cell); }
            var events = new InputEvents(cell, rootBinding, Credentials);
            var binding = new FlowUiExtendedActionBinding(rootBinding, target, request, events);
            Credentials(); return new InputActionBinding(root, binding, events, Credentials, action);
        }
        private sealed class InputActionBinding : IFlowNativeActionBinding<VisualElement>
        {
            private readonly FlowUiExtendedActionBinding _binding;
            private readonly InputEvents _events;
            private readonly Action _credentials;
            private readonly string _action;
            public VisualElement Root { get; }
            public string DriverName => "input-system";
            public string NextKind => _binding.NextKind;
            public bool ReadyForNext => _binding.ReadyForNext;
            public bool Dispatched => _binding.Dispatched;
            public bool ReadbackVerified => _binding.ReadbackVerified;
            public bool MutationUnverified => _binding.MutationUnverified;
            public int CompletedCalls => _binding.CompletedCalls;
            [Serializable] private sealed class Receipt
            {
                public string contract = "upilot.flow.input-system-keyboard/1", driver = "input-system", action;
                public string nativeChannel = "owned-input-test-fixture-device-queue-update", uiChannel = "explicit-uitoolkit-synthetic-bridge";
                public int queuedEvents, explicitUpdates, nativeReadbacks, uiBridgeEvents, focusRecoveryAttempts, replayedInputEvents;
                public bool readbackVerified, mutationUnverified;
            }
            public string ReceiptJson => JsonUtility.ToJson(new Receipt { action = _action, queuedEvents = _events.Queued,
                explicitUpdates = _events.Updates, nativeReadbacks = _events.NativeReadbacks, uiBridgeEvents = _events.Bridged,
                readbackVerified = ReadbackVerified, mutationUnverified = MutationUnverified,
                replayedInputEvents = _binding.ReplayedInputEvents, focusRecoveryAttempts = _binding.FocusRecoveryAttempts });
            internal InputActionBinding(VisualElement root, FlowUiExtendedActionBinding binding, InputEvents events, Action credentials, string action)
            { Root = root; _binding = binding; _events = events; _credentials = credentials; _action = action; }
            private Action Guard(Action original) => () => { original(); _credentials(); };
            public void DispatchOnce(string kind, string originalTicketId, Action checkOriginalOwner) =>
                _binding.DispatchOnce(kind, originalTicketId, Guard(checkOriginalOwner));
            public bool Observe(Action checkOriginalOwner) => _binding.Observe(Guard(checkOriginalOwner));
        }
        private sealed class InputEvents : FlowUiNativeEventDispatch
        {
            private readonly Cell _cell;
            private readonly FlowUiRootBinding _root;
            private readonly Action _credentials;
            private readonly HashSet<Key> _planned;
            private readonly Queue<Edge> _edges = new(); // Immutable descriptor order; no autonomous execution.
            private Edge _lastTextEdge;
            private VisualElement _lastTextTarget;
            internal int Queued, Updates, NativeReadbacks, Bridged;
            private sealed class Edge
            {
                internal readonly string Id = Guid.NewGuid().ToString("N");
                internal readonly KeyCode Key; internal readonly char Character; internal readonly EventModifiers Modifiers;
                internal readonly bool Down; internal readonly Key[] Before, After;
                internal long TextRevision; internal bool Updated;
                internal Edge(KeyCode key, char character, EventModifiers modifiers, bool down, Key[] before, Key[] after)
                { Key = key; Character = character; Modifiers = modifiers; Down = down; Before = before; After = after; }
            }
            internal InputEvents(Cell cell, FlowUiRootBinding root, Action credentials)
            { _cell = cell; _root = root; _credentials = credentials; _planned = new HashSet<Key>(Pressed()); }
            private Key[] Pressed() => _cell.Keyboard.allKeys.Where(k => k.isPressed).Select(k => k.keyCode).OrderBy(k => k).ToArray();
            private void RequireState(Key[] expected)
            { if (!Pressed().SequenceEqual(expected)) throw new InvalidOperationException("FLOW_INPUT_KEYBOARD_NATIVE_STATE_CHANGED"); }
            public override IReadOnlyList<FlowUiTextKeyEvent> TextEvents(char value) =>
                new[] { new FlowUiTextKeyEvent(KeyCode.None, value, EventModifiers.None, true, true) };
            public override IReadOnlyList<FlowUiTextKeyEvent> KeyEvents(KeyCode key)
            {
                if (key == KeyCode.Return || key == KeyCode.KeypadEnter || key == KeyCode.Tab)
                    return new[] { new FlowUiTextKeyEvent(key, '\0', EventModifiers.None, true, false),
                        new FlowUiTextKeyEvent(KeyCode.None, key == KeyCode.Tab ? '\t' : '\n', EventModifiers.None, true, false),
                        new FlowUiTextKeyEvent(key, '\0', EventModifiers.None, false, false) };
                return new[] { new FlowUiTextKeyEvent(key, '\0', EventModifiers.None, true, false),
                    new FlowUiTextKeyEvent(key, '\0', EventModifiers.None, false, false) };
            }
            public override IReadOnlyList<FlowUiKeyPreparation> PrepareKey(VisualElement target, KeyCode key, char character, EventModifiers modifiers, bool down)
            {
                var before = _planned.OrderBy(k => k).ToArray();
                if (key == KeyCode.None)
                {
                    if (character == '\0' || !down) throw new NotSupportedException("FLOW_INPUT_TEXT_EDGE_UNSUPPORTED");
                }
                else
                {
                    if (character != '\0' || !InputSystemKeyMapping.TryMap(key, out var mapped))
                        throw new NotSupportedException("FLOW_INPUT_KEY_MAPPING_UNSUPPORTED:" + key);
                    if (down ? !_planned.Add(mapped) : !_planned.Remove(mapped))
                        throw new InvalidOperationException("FLOW_INPUT_KEY_EDGE_BASELINE_INVALID");
                }
                var edge = new Edge(key, character, modifiers, down, before, _planned.OrderBy(k => k).ToArray()); _edges.Enqueue(edge);
                return new[] {
                    new FlowUiKeyPreparation("native-queue", guard => {
                        guard(); _credentials(); _root.RequireTarget(target); RequireState(edge.Before);
                        if (_cell.PendingOwner != null || _edges.Count == 0 || !ReferenceEquals(_edges.Peek(), edge))
                            throw new InvalidOperationException("FLOW_INPUT_PENDING_QUEUE_OR_EDGE_CHANGED");
                        _cell.PendingOwner = edge.Id; edge.TextRevision = _cell.TextRevision; Queued++;
                        guard();
                        if (key == KeyCode.None) NativeInput.QueueTextEvent(_cell.Keyboard, character);
                        else NativeInput.QueueStateEvent(_cell.Keyboard, new KeyboardState(edge.After));
                        guard(); _credentials();
                    }),
                    new FlowUiKeyPreparation("native-update", guard => {
                        guard(); _credentials(); RequireState(edge.Before);
                        if (_cell.PendingOwner != edge.Id || edge.Updated || _cell.UpdateAuthorized) throw new InvalidOperationException("FLOW_INPUT_UPDATE_REPLAY_OR_OWNER_CHANGED");
                        _cell.PendingUpdateFailed = true; _cell.UpdateGateConsumed = false;
                        guard(); _cell.UpdateAuthorized = true; Updates++;
                        try { NativeInput.Update(); } finally { _cell.UpdateAuthorized = false; }
                        guard(); _credentials(); RequireState(edge.After);
                        if (!_cell.UpdateGateConsumed || key == KeyCode.None && (_cell.TextRevision != edge.TextRevision + 1 || _cell.LastText != character)
                            || key != KeyCode.None && _cell.TextRevision != edge.TextRevision)
                            throw new InvalidOperationException("FLOW_INPUT_NATIVE_UPDATE_READBACK_UNCONFIRMED");
                        edge.Updated = true; NativeReadbacks++; _cell.PendingUpdateFailed = false;
                    }) };
            }
            public override void SendKey(VisualElement target, KeyCode key, char character, EventModifiers modifiers, bool down, Action guard, Action received)
            {
                guard(); _credentials();
                if (_edges.Count == 0) throw new InvalidOperationException("FLOW_INPUT_ORIGINAL_EDGE_MISSING");
                var edge = _edges.Peek();
                if (!edge.Updated || _cell.PendingOwner != edge.Id || edge.Key != key || edge.Character != character || edge.Modifiers != modifiers || edge.Down != down)
                    throw new InvalidOperationException("FLOW_INPUT_UI_BRIDGE_ORIGINAL_EDGE_MISMATCH");
                RequireState(edge.After);
                var focused = _root.Root.panel.focusController?.focusedElement as VisualElement;
                if (focused == null) throw new InvalidOperationException("FLOW_INPUT_UI_BRIDGE_FOCUS_REQUIRED");
                _root.RequireTarget(focused); FlowUiDispatcherGuard.RequireOpen(focused);
                if (down)
                {
                    int receipts = 0; void Read(KeyDownEvent value) { if (value.keyCode == key && value.character == character) receipts++; }
                    focused.RegisterCallback<KeyDownEvent>(Read, TrickleDown.TrickleDown);
                    // The public focus is retargeted at composite roots (for example TextField).
                    // Let the original panel dispatch to its focused leaf so text editing receives it.
                    try { using var value = KeyDownEvent.GetPooled(character, key, modifiers); guard(); focused.SendEvent(value); }
                    finally { focused.UnregisterCallback<KeyDownEvent>(Read, TrickleDown.TrickleDown); }
                    if (receipts != 1) throw new InvalidOperationException("FLOW_INPUT_UI_BRIDGE_DOWN_UNCONFIRMED");
                }
                else
                {
                    int receipts = 0; void Read(KeyUpEvent value) { if (value.keyCode == key && value.character == character) receipts++; }
                    focused.RegisterCallback<KeyUpEvent>(Read, TrickleDown.TrickleDown);
                    try { using var value = KeyUpEvent.GetPooled(character, key, modifiers); guard(); focused.SendEvent(value); }
                    finally { focused.UnregisterCallback<KeyUpEvent>(Read, TrickleDown.TrickleDown); }
                    if (receipts != 1) throw new InvalidOperationException("FLOW_INPUT_UI_BRIDGE_UP_UNCONFIRMED");
                }
                guard(); _credentials(); RequireState(edge.After); received(); Bridged++; _edges.Dequeue(); _cell.PendingOwner = null;
                _lastTextEdge = key == KeyCode.None && down ? edge : null; _lastTextTarget = target;
            }
            public override void ReplayUnappliedText(VisualElement target, char character,
                EventModifiers modifiers, Action guard, Action received)
            {
                guard(); _credentials();
                var edge = _lastTextEdge;
                if (edge == null || !ReferenceEquals(target, _lastTextTarget) || edge.Character != character
                    || edge.Modifiers != modifiers || _cell.PendingOwner != null)
                    throw new InvalidOperationException("FLOW_INPUT_TEXT_REPLAY_RECEIPT_MISMATCH");
                RequireState(edge.After); _root.RequireTarget(target);
                var focused = _root.Root.panel.focusController?.focusedElement as VisualElement;
                if (focused == null) throw new InvalidOperationException("FLOW_INPUT_UI_BRIDGE_FOCUS_REQUIRED");
                _root.RequireTarget(focused); FlowUiDispatcherGuard.RequireOpen(focused);
                int receipts = 0;
                using var value = KeyDownEvent.GetPooled(character, KeyCode.None, modifiers);
                void Read(KeyDownEvent actual) { if (ReferenceEquals(actual, value)) receipts++; }
                focused.RegisterCallback<KeyDownEvent>(Read, TrickleDown.TrickleDown);
                try { guard(); focused.SendEvent(value); }
                finally { focused.UnregisterCallback<KeyDownEvent>(Read, TrickleDown.TrickleDown); }
                guard(); _credentials(); RequireState(edge.After);
                if (receipts != 1) throw new InvalidOperationException("FLOW_INPUT_UI_BRIDGE_DOWN_UNCONFIRMED");
                // The original device event/update is already observed; never enqueue it again.
                received(); Bridged++;
            }
            public override void SendPointer(string kind, VisualElement target, Vector2 point, int button, int pressed, EventModifiers modifiers, Action guard, Action received, int clickCount = 1) =>
                throw new NotSupportedException("FLOW_INPUT_KEYBOARD_DRIVER_HAS_NO_POINTER_CAPABILITY");
            public override void SendCommand(VisualElement target, string command, bool validate, Action guard, Action received) =>
                throw new NotSupportedException("FLOW_INPUT_COMMAND_IS_NOT_A_KEYBOARD_DEVICE_ACTION");
            public override void SendWheel(VisualElement target, Vector2 delta, Action guard, Action received) =>
                throw new NotSupportedException("FLOW_INPUT_KEYBOARD_DRIVER_HAS_NO_WHEEL_CAPABILITY");
        }
    }
}
