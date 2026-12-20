using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;
using UnityEngine.UIElements;
using UnityEngine.UIElements.TestFramework;

namespace CodingRiver.UPilot.Flow.Providers.UIToolkitTestFramework
{
    public partial class OfficialUiToolkitFixtureResources
    {
        public override IFlowNativeActionBinding<VisualElement> BindReadyAction(string runId, string activationId,
            string hostFactsJson, string uiFactsJson, string action, string argumentsJson, Action checkOriginalOwner)
        {
            if (checkOriginalOwner == null) throw new ArgumentNullException(nameof(checkOriginalOwner));
            checkOriginalOwner();
            if (FlowMenuActionRequest.IsAction(action))
                return BindReadyMenuAction(runId, activationId, hostFactsJson, uiFactsJson, action, argumentsJson, checkOriginalOwner);
            var root = ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson);
            var envelope = Object(argumentsJson); Fields(envelope, "contract", "actionKey", "displayName", "parameters");
            if (Text(envelope, "contract") != "upilot.flow.ui-action/1" || Text(envelope, "actionKey") != "flow.ui.action/" + action)
                throw new FormatException("FLOW_UI_NATIVE_ACTION_CONTRACT_MISMATCH");
            var parameters = Field(envelope, "parameters"); Fields(parameters, FlowUiExtendedActionRequest.Fields(action));
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var field in parameters.Elements())
            {
                if ((string)field.Attribute("type") != "string") throw new FormatException("FLOW_UI_NATIVE_ACTION_STRING_ARGUMENT_REQUIRED");
                values.Add(FlowJsonSchema.Name(field), field.Value);
            }
            var request = new FlowUiExtendedActionRequest(action, values);
            if (request.Get("driver") != FlowOfficialUiToolkit.EditorDriver) throw new InvalidOperationException("FLOW_UI_REQUESTED_DRIVER_PROVIDER_MISMATCH");
            if (action != "execute_command" && action != "validate_command" && action != "navigate_breadcrumb" && action != "click" && action != "double_click" && action != "press_key" && action != "type_text" && action != "press_key_combination" && action != "hover" && action != "drag"
                && action != "drag_scroller" && !(action == "scroll" && request.Get("mode", "wheel") == "wheel"))
                throw new NotSupportedException("FLOW_UI_NATIVE_ACTION_SEMANTICS_UNSUPPORTED");
            var rootBinding = new FlowUiRootBinding(root); var target = FlowUiSelector.Unique(request.FindStart(rootBinding));
            if (target == null || !ElementVisibilityEvaluator.IsVisible(target)) throw new InvalidOperationException("FLOW_UI_NATIVE_TARGET_NOT_READY");
            var session = Object(uiFactsJson); string lease = Text(session, "sessionLease");
            if (!_simulators.TryGetValue(lease, out var simulator)) throw new InvalidOperationException("FLOW_UI_NATIVE_SIMULATOR_LEASE_MISSING");
            void Credentials()
            {
                if (!ReferenceEquals(ResolveReadyRoot(runId, activationId, hostFactsJson, uiFactsJson), root)
                    || !_simulators.TryGetValue(lease, out var current) || !ReferenceEquals(current, simulator))
                    throw new InvalidOperationException("FLOW_UI_NATIVE_ORIGINAL_SIMULATOR_CHANGED");
            }
            var events = new OfficialEvents(simulator, root, Credentials, action);
            var binding = new FlowUiExtendedActionBinding(rootBinding, target, request, events);
            checkOriginalOwner(); Credentials();
            return new OfficialActionBinding(root, binding, Credentials, action);
        }

        private sealed class OfficialActionBinding : IFlowNativeActionBinding<VisualElement>
        {
            private readonly FlowUiExtendedActionBinding _binding;
            private readonly Action _credentials;
            private readonly string _action;
            public VisualElement Root { get; }
            public string DriverName => FlowOfficialUiToolkit.EditorDriver;
            public string NextKind => _binding.NextKind;
            public bool ReadyForNext => _binding.ReadyForNext;
            public bool Dispatched => _binding.Dispatched;
            public bool ReadbackVerified => _binding.ReadbackVerified;
            public bool MutationUnverified => _binding.MutationUnverified;
            public int CompletedCalls => _binding.CompletedCalls;
            [Serializable] private sealed class Receipt
            {
                public string contract = "upilot.flow.official-sdk-events/1", driver = FlowOfficialUiToolkit.EditorDriver, action, readbackScope, pointerPlanJson;
                public int nativeCallsCompleted, focusRecoveryAttempts, replayedInputEvents;
                public bool nativeEffectDispatched, readbackVerified, mutationUnverified;
            }
            public string ReceiptJson => JsonUtility.ToJson(new Receipt { action = _action, pointerPlanJson = _binding.PointerPlanJson, nativeCallsCompleted = CompletedCalls, replayedInputEvents = _binding.ReplayedInputEvents, focusRecoveryAttempts = _binding.FocusRecoveryAttempts,
                nativeEffectDispatched = Dispatched, readbackVerified = ReadbackVerified, mutationUnverified = MutationUnverified,
                readbackScope = _action == "type_text" ? "text-buffer-selection-focus" : "delivered-native-event-edges" });
            internal OfficialActionBinding(VisualElement root, FlowUiExtendedActionBinding binding, Action credentials, string action)
            { Root = root; _binding = binding; _credentials = credentials; _action = action; }
            private Action Guard(Action original)
            {
                if (original == null) throw new ArgumentNullException(nameof(original));
                return () => { original(); _credentials(); };
            }
            public void DispatchOnce(string kind, string originalTicketId, Action checkOriginalOwner) =>
                _binding.DispatchOnce(kind, originalTicketId, Guard(checkOriginalOwner));
            public bool Observe(Action checkOriginalOwner) => _binding.Observe(Guard(checkOriginalOwner));
        }

        /// <summary>Uses the selected SDK's single-event factories under the original continuation.</summary>
        private sealed class OfficialEvents : FlowUiNativeEventDispatch
        {
            public override void ReplayUnappliedText(VisualElement target, char character,
                EventModifiers modifiers, Action guard, Action received) =>
                SendKey(target, KeyCode.None, character, modifiers, true, guard, received);
            private readonly PanelSimulator _simulator;
            private readonly VisualElement _root;
            private readonly Action _credentials;
            private readonly string _action;
            private readonly double _timePerEvent;
            private readonly Dictionary<char, (KeyCode, EventModifiers)> _mapping;
            private static readonly MethodInfo KeyEvent = Method("MakeKeyEvent", typeof(EventType), typeof(KeyCode), typeof(char), typeof(EventModifiers));
#if UNITY_6000_3
            private static readonly MethodInfo MouseDown = Method("MakeMouseDownAt", typeof(Vector3), typeof(MouseButton), typeof(EventModifiers), typeof(int), typeof(Ray?));
            private static readonly MethodInfo MouseUp = Method("MakeMouseUpAt", typeof(Vector3), typeof(MouseButton), typeof(EventModifiers), typeof(int), typeof(Ray?));
            private static readonly MethodInfo MouseMove = Method("MakeMouseMoveTo", typeof(Vector3), typeof(MouseButton), typeof(EventModifiers), typeof(int), typeof(Ray?));
            private static readonly MethodInfo Wheel = Method("MakeScrollWheelEvent", typeof(Vector2), typeof(Vector3), typeof(Ray?));
            private static EventBase PointerEvent(MethodInfo method, Vector2 point, MouseButton button, EventModifiers modifiers, int count) =>
                (EventBase)Invoke(method, (Vector3)point, button, modifiers, count, null);
            private static EventBase WheelEventAt(Vector2 delta, Vector2 point) => (EventBase)Invoke(Wheel, delta, (Vector3)point, null);
#else
            private static readonly MethodInfo MouseDown = Method("MakeMouseDownAt", typeof(Vector2), typeof(MouseButton), typeof(EventModifiers), typeof(int));
            private static readonly MethodInfo MouseUp = Method("MakeMouseUpAt", typeof(Vector2), typeof(MouseButton), typeof(EventModifiers), typeof(int));
            private static readonly MethodInfo MouseMove = Method("MakeMouseMoveTo", typeof(Vector2), typeof(MouseButton), typeof(EventModifiers), typeof(int));
            private static readonly MethodInfo Wheel = Method("MakeScrollWheelEvent", typeof(Vector2), typeof(Vector2));
            private static EventBase PointerEvent(MethodInfo method, Vector2 point, MouseButton button, EventModifiers modifiers, int count) =>
                (EventBase)Invoke(method, point, button, modifiers, count);
            private static EventBase WheelEventAt(Vector2 delta, Vector2 point) => (EventBase)Invoke(Wheel, delta, point);
#endif
            private static readonly MethodInfo CommandEvent = Method("MakeCommandEvent", typeof(EventType), typeof(string));
            private static readonly MethodInfo FunctionModifier = Method("ShouldSendFunctionModifier", typeof(KeyCode));
            private static readonly FieldInfo Mapping = EventHelpers?.GetField("charKeyCodeModifiersMapping", BindingFlags.Static | BindingFlags.NonPublic);
            private static MethodInfo Method(string name, params Type[] arguments) => EventHelpers?.GetMethod(name,
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, null, arguments, null);
            internal OfficialEvents(PanelSimulator simulator, VisualElement root, Action credentials, string action)
            {
                _simulator = simulator; _root = root; _credentials = credentials; _action = action; _timePerEvent = simulator.timePerSimulatedFrame;
                if (KeyEvent == null || MouseDown == null || MouseUp == null || MouseMove == null || Wheel == null || CommandEvent == null || FunctionModifier == null
                    || Mapping?.GetValue(null) is not Dictionary<char, (KeyCode, EventModifiers)> mapping
                    || double.IsNaN(_timePerEvent) || double.IsInfinity(_timePerEvent) || _timePerEvent < 0)
                    throw new NotSupportedException("FLOW_UI_TEST_FRAMEWORK_SINGLE_EVENT_API_UNSUPPORTED");
                _mapping = new Dictionary<char, (KeyCode, EventModifiers)>(mapping);
            }
            private void RequireCredentials(Action guard)
            {
                guard(); _credentials();
                if (_simulator.timePerSimulatedFrame != _timePerEvent || !ReferenceEquals(_simulator.rootVisualElement, _root)
                    || Mapping.GetValue(null) is not Dictionary<char, (KeyCode, EventModifiers)> current
                    || current.Count != _mapping.Count || _mapping.Any(pair => !current.TryGetValue(pair.Key, out var value) || value != pair.Value))
                    throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_EVENT_CONFIGURATION_CHANGED");
            }
            public override IReadOnlyList<FlowUiTextKeyEvent> TextEvents(char character)
            {
                if (!_mapping.TryGetValue(character, out var mapping))
                    return new[] { new FlowUiTextKeyEvent(KeyCode.None, character, EventModifiers.None, true, true) };
                return new[] {
                    new FlowUiTextKeyEvent(mapping.Item1, '\0', mapping.Item2, true, false),
                    new FlowUiTextKeyEvent(KeyCode.None, character, mapping.Item2, true, true),
                    new FlowUiTextKeyEvent(mapping.Item1, '\0', mapping.Item2, false, false) };
            }
            public override IReadOnlyList<FlowUiTextKeyEvent> KeyEvents(KeyCode key)
            {
                if (key == KeyCode.Return || key == KeyCode.KeypadEnter || key == KeyCode.Tab)
                    return new[] {
                        new FlowUiTextKeyEvent(key, '\0', EventModifiers.None, true, false),
                        new FlowUiTextKeyEvent(KeyCode.None, key == KeyCode.Tab ? '\t' : '\n', EventModifiers.None, true, false),
                        new FlowUiTextKeyEvent(key, '\0', EventModifiers.None, false, false) };
                return new[] {
                    new FlowUiTextKeyEvent(key, '\0', EventModifiers.None, true, false),
                    new FlowUiTextKeyEvent(key, '\0', EventModifiers.None, false, false) };
            }
            private static object Invoke(MethodInfo method, params object[] arguments)
            {
                try { return method.Invoke(null, arguments); }
                catch (TargetInvocationException error) when (error.InnerException != null)
                { ExceptionDispatchInfo.Capture(error.InnerException).Throw(); throw; }
            }
            private void Send<T>(EventBase native, VisualElement observationTarget, Action guard, Action received,
                Func<T, bool> expected) where T : EventBase<T>, new()
            {
                using (native)
                {
                    if (native is not T) throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_NATIVE_EVENT_TYPE_CHANGED");
                    int receipts = 0;
                    int observed = 0;
                    string observation = "none";
                    void Observe(T value)
                    {
                        observed++;
                        var target = value.target as VisualElement;
                        observation = "sameEvent=" + ReferenceEquals(value, native) + ";target="
                            + target?.GetType().Name + ":" + target?.name;
                        if (value is IPointerEvent pointer)
                            observation += ";button=" + pointer.button + ";pressed=" + pointer.pressedButtons;
                        if (ReferenceEquals(value, native) && expected(value)) { receipts++; received(); }
                    }
                    observationTarget.RegisterCallback<T>(Observe, TrickleDown.TrickleDown);
                    try
                    {
                        RequireCredentials(guard);
                        // This is the SDK's own VisualElement Dispatch path. Event targeting/picking is native.
                        _root.SendEvent(native);
                        RequireCredentials(guard);
                        if (receipts != 1) throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_NATIVE_EVENT_RECEIPT_UNVERIFIED"
                            + " action=" + _action + " event=" + typeof(T).Name + " receipts=" + receipts
                            + " observed=" + observed + " " + observation);
                        PanelSimulator.IncrementCurrentTime(_timePerEvent);
                    }
                    finally { observationTarget.UnregisterCallback<T>(Observe, TrickleDown.TrickleDown); }
                }
            }
            public override void SendKey(VisualElement target, KeyCode key, char character,
                EventModifiers modifiers, bool down, Action guard, Action received)
            {
                RequireCredentials(guard);
                if (character == '\0' && (bool)Invoke(FunctionModifier, key)) modifiers |= EventModifiers.FunctionKey;
                var native = (EventBase)Invoke(KeyEvent, down ? EventType.KeyDown : EventType.KeyUp, key, character, modifiers);
                if (down) Send<KeyDownEvent>(native, _root, guard, received, value => value.keyCode == key && value.character == character && WithinRoot(value.target));
                else Send<KeyUpEvent>(native, _root, guard, received, value => value.keyCode == key && value.character == character && WithinRoot(value.target));
            }
            public override void SendPointer(string kind, VisualElement target, Vector2 point,
                int button, int pressed, EventModifiers modifiers, Action guard, Action received, int clickCount = 1)
            {
                RequireCredentials(guard);
                VisualElement observationTarget = _root;
#if UNITY_6000_3
                // A captured edge can be delivered directly to its captor on this SDK.
                // Register there before dispatch and keep native routing and target verification.
                if (kind != "down" && _root.panel.GetCapturingElement(PointerId.mousePointerId) is IEventHandler captor)
                {
                    if (captor is not VisualElement element || !WithinRoot(element))
                        throw new InvalidOperationException("FLOW_UI_TEST_FRAMEWORK_POINTER_CAPTURE_SCOPE_CHANGED");
                    observationTarget = element;
                }
#endif
                // Observe the original panel's event path, allowing native pointer capture and picking.
                // The enclosing binding separately preserves exact source/destination credentials.
                if (kind == "down")
                    Send<PointerDownEvent>(PointerEvent(MouseDown, point, (MouseButton)button, modifiers, clickCount), observationTarget, guard, received,
                        value => value.button == button && value.pressedButtons == pressed && PointerTarget(value.target, target));
                else if (kind == "up")
                    Send<PointerUpEvent>(PointerEvent(MouseUp, point, (MouseButton)button, modifiers, clickCount), observationTarget, guard, received,
                        value => value.button == button && value.pressedButtons == pressed && PointerTarget(value.target, target));
                else if (kind == "move")
                    Send<PointerMoveEvent>(PointerEvent(MouseMove, point, MouseButton.LeftMouse, modifiers, clickCount), observationTarget, guard, received,
                        value => value.pressedButtons == pressed && PointerTarget(value.target, target));
                else throw new ArgumentException("FLOW_UI_TEST_FRAMEWORK_POINTER_KIND_INVALID");
            }
            private bool PointerTarget(IEventHandler actual, VisualElement intended) =>
                _action == "drag" || _action == "drag_scroller" ? WithinRoot(actual)
                : actual is VisualElement element && FlowUiRootBinding.Contains(intended, element);
            private bool WithinRoot(IEventHandler target) => target is VisualElement element && FlowUiRootBinding.Contains(_root, element);
            public override void SendCommand(VisualElement target, string command, bool validate, Action guard, Action received)
            {
                RequireCredentials(guard);
                var native = (EventBase)Invoke(CommandEvent, validate ? EventType.ValidateCommand : EventType.ExecuteCommand, command);
                if (validate) Send<ValidateCommandEvent>(native, target, guard, received, value => value.commandName == command);
                else Send<ExecuteCommandEvent>(native, target, guard, received, value => value.commandName == command);
            }
            public override void SendWheel(VisualElement target, Vector2 delta, Action guard, Action received)
            {
                RequireCredentials(guard);
                Send<WheelEvent>(WheelEventAt(delta, target.worldBound.center), _root, guard, received,
                    value => (value.delta - (Vector3)delta).sqrMagnitude <= 0.0001f && value.target is VisualElement element && FlowUiRootBinding.Contains(target, element));
            }
        }
    }
}
