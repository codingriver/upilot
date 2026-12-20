using CodingRiver.UPilot.Flow;
using System;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed class RuntimeUiStepArguments
    {
        internal string backend, elementName, scrollElementName, text, mode, strategy, condition, op;
        internal FlowObjectSelector target, scrollTarget;
        internal bool scrollCondition;
        internal FlowValue expected;
        internal double tolerance;
        internal static RuntimeUiStepArguments Parse(string json, string kind)
        {
            var common = new[] { "backend", "target", "elementName" };
            var fields = kind == "input" ? common.Concat(new[] { "text", "mode", "strategy" }).ToArray()
                : kind == "click" ? common : common.Concat(new[] { "condition", "expected", "valueType", "op", "tolerance", "scrollTarget", "scrollElementName" }).ToArray();
            var root = FlowCapabilityJson.Object(json, fields);
            var a = new RuntimeUiStepArguments { backend = FlowCapabilityJson.String(root, "backend", required: true),
                elementName = FlowCapabilityJson.String(root, "elementName"), target = FlowTargetJson.Selector(root.Element("target")) };
            if (a.backend != "uitoolkit" && a.backend != "ugui" && a.backend != "tmp") throw new FormatException("backend must be uitoolkit, ugui or tmp.");
            if (root.Element("elementName") != null && string.IsNullOrWhiteSpace(a.elementName)) throw new FormatException("elementName must be nonempty when supplied.");
            if (a.backend != "uitoolkit" && root.Element("elementName") != null) throw new FormatException("uGUI/TMP controls use the exact target GameObject without elementName.");
            if (a.backend == "uitoolkit" && (kind == "click" || kind == "input") && string.IsNullOrWhiteSpace(a.elementName))
                throw new FormatException("UI Toolkit actions require an exact elementName.");
            if (kind == "input")
            {
                var text = root.Element("text");
                if (text == null) throw new FormatException("text is required, including for empty replacement.");
                FlowStepJsonCodec.RequireType(text, "string"); a.text = text.Value;
                if (a.text.Length > 4096) throw new FormatException("text must contain at most 4096 characters.");
                a.strategy = FlowTextStrategy.Parse(root);
                a.mode = FlowCapabilityJson.String(root, "mode", "replace");
                if (a.mode != "replace" && a.mode != "append") throw new FormatException("mode must be replace or append.");
            }
            if (kind == "wait" || kind == "assert")
            {
                a.condition = FlowCapabilityJson.String(root, "condition", "exists");
                bool viewport = a.condition == "inViewport" || a.condition == "fullyInViewport";
                bool numeric = a.condition == "horizontalNormalizedPosition" || a.condition == "verticalNormalizedPosition" ||
                    a.condition == "scrollVelocityX" || a.condition == "scrollVelocityY";
                a.scrollCondition = viewport || numeric || a.condition == "scrollSettled";
                bool toolkit = a.backend == "uitoolkit";
                if (a.scrollCondition && (a.backend == "tmp" || toolkit && string.IsNullOrEmpty(a.elementName)))
                    throw new FormatException("Scroll observations require ugui or a named UI Toolkit element.");
                bool hasList = root.Element("scrollTarget") != null;
                if (!viewport && hasList || viewport && !toolkit && !hasList ||
                    (viewport && toolkit) != (root.Element("scrollElementName") != null))
                    throw new FormatException("Specify the containing list only for viewport conditions.");
                if (viewport && toolkit)
                {
                    a.scrollElementName = FlowCapabilityJson.String(root, "scrollElementName", required: true);
                    if (string.IsNullOrWhiteSpace(a.scrollElementName)) throw new FormatException("Expected a ScrollView name.");
                }
                if (hasList) a.scrollTarget = FlowTargetJson.Selector(root.Element("scrollTarget"));
                bool boolean = viewport || a.condition == "scrollSettled" || new[] { "exists", "enabled", "visible", "interactable", "focused" }.Contains(a.condition);
                if (!boolean && !numeric && a.condition != "text" && a.condition != "value") throw new FormatException("Unsupported runtime UI condition.");
                if (a.condition != "value" && root.Element("valueType") != null) throw new FormatException("valueType is supported only for the value condition.");
                string type = numeric ? "number" : boolean ? "boolean" : a.condition == "text" ? "string" : FlowCapabilityJson.String(root, "valueType", "string");
                if (!new[] { "boolean", "string", "integer", "number" }.Contains(type)) throw new FormatException("Unsupported runtime UI valueType.");
                var expected = root.Element("expected");
                a.expected = expected == null && boolean ? FlowValue.Boolean(true)
                    : FlowValue.FromJson(type, FlowCapabilityJson.Json(expected));
                a.op = FlowCapabilityJson.String(root, "op", "eq");
                if (a.op == "approx" && root.Element("tolerance") == null)
                    throw new FormatException("approx requires an explicit tolerance.");
                a.tolerance = FlowCapabilityJson.Number(root, "tolerance");
                FlowValueComparer.ValidateComparison(a.expected, a.op, a.tolerance);
            }
            return a;
        }
    }

    [Serializable]
    internal class RuntimeUiStepCheckpoint
    {
        public bool intent;
        public string strategy, inputPath, focusScope;
        public bool requiresOsForeground;
        public FlowObjectBinding targetIdentity;
        public RuntimeUiObservation beforeObserved, observed;
        public RuntimeUiActionReceipt receipt;
        public string jobId, jobStatus;
        public string beforeValue, expectedValue, observedValue;
        public bool valueVerified;
        public int focusRecoveryAttempts;
        public int appliedInputEvents, plannedInputEvents;
        public long deadlineUtcMs;
        public string condition, op, reason, velocitySource;
        public FlowValue expected, actual;
        public double tolerance;
        public bool matched;
        public long observedAtUtcMs;
        public RuntimeUiHitSample geometry;
    }

    [Serializable]
    internal sealed class RuntimeUiClickCheckpoint : RuntimeUiStepCheckpoint
    {
        public RuntimeUiClickEvidence clickFailure;
        public RuntimeUiHitSample deferredAdmission;
    }

    /// <summary>One action or read-only condition, driven entirely by the existing Step executor.</summary>
    public abstract class RuntimeUiAutomationStep : FlowPhasedStepBase, IFlowStepMetadataProvider, IFlowPhaseContinuationStep
    {
        protected abstract string Kind { get; }
        private RuntimeUiStepArguments _arguments;
        private FlowObjectBinding _object;
        private RuntimeUiBinding _control;
        private RuntimeUiInputJob _input;
        private RuntimeUiStepCheckpoint _checkpoint;
        private string _lastCheckpoint;
        private string _phaseBindingToken;
        private bool _inputRequested;
        private int _deferredAssignmentFrame = -1;
        private FlowFocusBudget _focusBudget;
        private RuntimeUiInputSequence _inputSequence;
        [Serializable] private sealed class PhaseIntent
        { public string bindingToken, serviceLifetime, arguments, checkpointJson; }
        private PhaseIntent _phaseIntent;

        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { RuntimeUiStepArguments.Parse(arguments, Kind); return ValidationOk(); }
            catch (FormatException ex) { return ValidationError("RUNTIME_UI_ARGUMENT_INVALID", ex.Message); }
        }

        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            _arguments = RuntimeUiStepArguments.Parse(arguments, Kind);
            _checkpoint = Kind == "click" ? new RuntimeUiClickCheckpoint() : new RuntimeUiStepCheckpoint();
            _checkpoint.requiresOsForeground = false;
            _checkpoint.strategy = _arguments.strategy;
            _checkpoint.inputPath = Kind == "input" ? (_arguments.strategy == "keyboard" ? "unity-component-key-events" : "unity-component-setter")
                : Kind == "click" ? "unity-component-pointer-events" : "read-only";
            _checkpoint.focusScope = Kind == "input" && _arguments.strategy != "set" ? "runtime-control" : "none";
            try
            {
                RuntimeUiAutomationService.RequirePlayMode();
                RuntimeUiAutomationService.RequireBackendAvailable(_arguments.backend);
                if (Kind == "wait" || Kind == "assert")
                {
                    Observe(runId, instanceId);
                    if (AcceptedExecution && IsRunning) ProposePhase(runId, instanceId, "observe0", "runtimeUi.observe");
                    return;
                }
                Resolve(false);
                PreviewControl(false);
                _checkpoint.targetIdentity = _object;
                _checkpoint.intent = true;
                Save(runId, instanceId); // Durable exact target + intent before focus, pointer or keyboard events.
                if (AcceptedExecution)
                {
                    _phaseBindingToken = Guid.NewGuid().ToString("N");
                    if (Kind == "input")
                    {
                        _checkpoint.beforeObserved = RuntimeUiAutomationService.FreezePhasedInput(_control, observed => {
                            _checkpoint.beforeObserved = _checkpoint.observed = observed;
                            _checkpoint.beforeValue = observed.text ?? "";
                            Save(runId, instanceId);
                        }, allowCanvasPending: _arguments.strategy == "set");
                        _checkpoint.beforeValue = _checkpoint.beforeObserved.text ?? "";
                        _checkpoint.expectedValue = _arguments.mode == "append" ? _checkpoint.beforeValue + _arguments.text : _arguments.text;
                        if (_arguments.strategy == "keyboard")
                        {
                            _inputSequence = RuntimeUiAutomationService.CreatePhasedInputSequence(_control, _checkpoint.beforeValue, _arguments.text, _arguments.mode);
                            _checkpoint.plannedInputEvents = _inputSequence.Edges.Count;
                        }
                        else if (_arguments.mode == "append" && _checkpoint.beforeObserved.value != _checkpoint.beforeValue)
                            throw new FlowStepException("RUNTIME_UI_INPUT_BASELINE_CHANGED", "Use keyboard to append to an uncommitted editing buffer.");
                        _checkpoint.deadlineUtcMs = FlowStepServices.Current.CallbackExecutionDeadlineUtcMs;
                        _checkpoint.jobId = ""; _checkpoint.jobStatus = _arguments.strategy == "set" ? "awaitingAssignment" : "awaitingFocusPhase";
                        Save(runId, instanceId);
                    }
                    _phaseIntent = new PhaseIntent { bindingToken = _phaseBindingToken, arguments = arguments,
                        serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime,
                        checkpointJson = JsonUtility.ToJson(_checkpoint) };
                    ProposePhase(runId, instanceId, Kind == "click" ? "click" : _arguments.strategy == "set" ? "assign" : "focus",
                        Kind == "click" ? "runtimeUi.click" : _arguments.strategy == "set" ? "runtimeUi.input.dispatch" : "runtimeUi.input.focus", JsonUtility.ToJson(_phaseIntent));
                    return;
                }
                if (Kind == "click")
                {
                    DispatchClick(runId, instanceId, null);
                    Save(runId, instanceId);
                    PublishAction(runId, instanceId, _checkpoint.receipt);
                    Succeed();
                }
                else
                {
                    if (_arguments.strategy != "keyboard")
                        throw new FlowStepException("RUNTIME_UI_SET_UNSUPPORTED", "Whole-string input requires a committed Flow phase.");
                    _input = RuntimeUiAutomationService.StartInput(runId, instanceId, _control, _arguments.text, _arguments.mode,
                        FlowStepServices.Current.CallbackExecutionDeadlineUtcMs);
                    RecordInput(runId, instanceId);
                }
            }
            catch (RuntimeUiAutomationException ex) { throw new FlowStepException(ex.Code, ex.Message, ex); }
        }

        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (AcceptedExecution) return base.Poll(runId, instanceId, contextJson, arguments);
            if (IsRunning)
            {
                try
                {
                    if (Kind == "wait" || MultiSample) Observe(runId, instanceId);
                    else if (Kind == "input")
                    {
                        if (_input == null) throw new FlowStepException("RUNTIME_UI_INPUT_UNKNOWN", "The original input job is unavailable; it will not be replayed.");
                        else
                        {
                            RecordInput(runId, instanceId);
                            if (_input.status == "succeeded") { PublishAction(runId, instanceId, _input.receipt); Succeed(); }
                            else if (_input.Terminal) throw new FlowStepException(_input.errorCode ?? "RUNTIME_UI_INPUT_CANCELED",
                                _input.errorMessage ?? "The original input did not complete.", _input.failure);
                        }
                    }
                }
                catch (RuntimeUiAutomationException ex) { throw new FlowStepException(ex.Code, ex.Message, ex); }
            }
            return base.Poll(runId, instanceId, contextJson, arguments);
        }

        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase.Operation == "runtimeUi.observe")
            {
                RequirePhase(phase, "runtimeUi.observe");
                if (_arguments == null || Kind != "wait" && !MultiSample) throw new InvalidOperationException("STEP_OBSERVATION_BINDING_MISSING");
                Observe(phase.RunId, phase.InstanceId); return;
            }
            var intent = JsonUtility.FromJson<PhaseIntent>(phase.PayloadJson);
            if (intent == null || _control == null || _object == null || intent.bindingToken != _phaseBindingToken || intent.arguments != phase.Arguments)
                throw new FlowStepException("RUNTIME_UI_PHASE_BINDING_STALE", "The original native binding is missing or belongs to another occurrence; it will not be rebound.");
            var frozen = JsonUtility.FromJson<RuntimeUiStepCheckpoint>(intent.checkpointJson);
            if (frozen?.targetIdentity == null || JsonUtility.ToJson(frozen.targetIdentity) != JsonUtility.ToJson(_object))
                throw new FlowStepException("RUNTIME_UI_PHASE_BINDING_STALE", "The frozen original object identity changed.");
            FlowTargetService.ResolveObject(_arguments.target, _object);
            Action guard = () => RequireOriginalNativeContinuation(phase, intent.serviceLifetime);
            if (phase.Operation == "runtimeUi.click")
            {
                RequirePhase(phase, "runtimeUi.click");
                DispatchClick(phase.RunId, phase.InstanceId, guard);
                if (_checkpoint.jobStatus == "awaitingCanvasFrame")
                {
                    Save(phase.RunId, phase.InstanceId);
                    return;
                }
                Save(phase.RunId, phase.InstanceId); PublishAction(phase.RunId, phase.InstanceId, _checkpoint.receipt); Succeed(); return;
            }
            if (phase.Operation == "runtimeUi.input.focus")
            {
                RequirePhase(phase, "runtimeUi.input.focus");
                guard();
                _focusBudget ??= new FlowFocusBudget(UPilotFocusController.RuntimeTargetKey(_control));
                if (RuntimeUiAutomationService.IsPhasedInputFocused(_control)) _focusBudget.ObserveFocused();
                else {
                    _focusBudget.BeforeAcquire("RUNTIME_UI_FOCUS_RETRY_LIMIT_EXCEEDED");
                    if (_focusBudget.RecoveryAttempts > 0)
                        FlowStepDiagnostics.Capture().Warning($"[UPilot Flow] Runtime input focus recovery {_focusBudget.RecoveryAttempts}/3; input contents omitted.");
                    RuntimeUiAutomationService.PreparePhasedInput(_control, _inputSequence?.Buffer ?? frozen.beforeValue, guard);
                }
                _checkpoint.focusRecoveryAttempts = _focusBudget.RecoveryAttempts;
                _checkpoint.jobStatus = "awaitingFocusObservation"; Save(phase.RunId, phase.InstanceId); return;
            }
            RequirePhase(phase, "runtimeUi.input.dispatch");
            RuntimeUiObservation observed;
            if (_arguments.strategy != "keyboard")
            {
                bool requireFocus = _arguments.strategy == "focus_set";
                _checkpoint.receipt = RuntimeUiAutomationService.TrySetPhasedText(_control, frozen.beforeObserved,
                    frozen.expectedValue, requireFocus, guard, out observed, current =>
                    {
                        bool pending = RuntimeUiAutomationService.AwaitingAssignment(current, frozen.beforeObserved, requireFocus);
                        RecordAssignmentCheck(phase, current, pending);
                    }, allowSetDeferral: !requireFocus);
                if (_checkpoint.receipt == null)
                {
                    // The Canvas changed after planning. No setter ran, so only dispatch may be planned again.
                    _deferredAssignmentFrame = Time.frameCount;
                    _inputRequested = false;
                    return;
                }
                _checkpoint.observed = observed;
                _checkpoint.reason = "";
                _checkpoint.observedValue = observed.text;
                _checkpoint.valueVerified = observed.hasText && observed.hasValue &&
                    observed.text == frozen.expectedValue && observed.value == frozen.expectedValue;
                _checkpoint.jobStatus = _checkpoint.valueVerified ? "succeeded" : "valueMismatch";
                Save(phase.RunId, phase.InstanceId);
                if (!_checkpoint.valueVerified)
                    throw new FlowStepException("RUNTIME_UI_INPUT_VALUE_MISMATCH", "Whole-string assignment did not retain the expected text and value.");
                PublishAction(phase.RunId, phase.InstanceId, _checkpoint.receipt);
                Succeed(); return;
            }
            try
            {
                _checkpoint.receipt = RuntimeUiAutomationService.DispatchPhasedInput(_control, _inputSequence,
                    frozen.expectedValue, guard, out observed);
            }
            catch (RuntimeUiAutomationException error) when (error.Code == "RUNTIME_UI_FOCUS_UNVERIFIED")
            {
                guard(); observed = RuntimeUiAutomationService.Observe(_control);
                if (!observed.hasText) throw;
                string actual = observed.text ?? "";
                if (actual != _inputSequence.Buffer)
                    throw new FlowStepException("RUNTIME_UI_REPLAY_UNSAFE", "The buffer differs from the last verified original input event.", error);
                _inputRequested = false; _checkpoint.appliedInputEvents = _inputSequence.Next;
                _checkpoint.observed = observed; _checkpoint.observedValue = actual;
                _checkpoint.jobStatus = "awaitingFocusRecovery";
                Save(phase.RunId, phase.InstanceId); return;
            }
            _checkpoint.observed = observed; _checkpoint.observedValue = observed.text; _checkpoint.valueVerified = true;
            _checkpoint.appliedInputEvents = _inputSequence.Next;
            _checkpoint.jobStatus = "succeeded"; Save(phase.RunId, phase.InstanceId);
            PublishAction(phase.RunId, phase.InstanceId, _checkpoint.receipt); Succeed();
        }
        private void RecordAssignmentCheck(FlowCommittedPhase phase, RuntimeUiObservation current, bool pending)
        {
            _checkpoint.observed = current;
            _checkpoint.observedValue = current.text;
            _checkpoint.jobStatus = pending ? "awaitingInputFrame" : "checkingAssignment";
            _checkpoint.reason = current.InteractionReason ?? "";
            Save(phase.RunId, phase.InstanceId);
        }

        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (_checkpoint is RuntimeUiClickCheckpoint click && click.jobStatus == "awaitingCanvasFrame" && IsRunning)
            {
                var previous = continuation.PreviousPhase;
                if (previous?.Operation != "runtimeUi.click" || click.deferredAdmission == null)
                    throw new InvalidOperationException("FLOW_PHASE_PREDECESSOR_MISMATCH");
                if (Time.frameCount == click.deferredAdmission.frame ||
                    RuntimeUiAutomationService.Observe(_control).CanvasFramePending) return;
                ProposePhase(previous.RunId, previous.InstanceId, "click" + continuation.ObservationRevision, "runtimeUi.click",
                    JsonUtility.ToJson(_phaseIntent), predecessorTicketId: previous.TicketId);
                return;
            }
            if ((Kind == "wait" || MultiSample) && IsRunning)
            {
                var previous = continuation.PreviousPhase;
                if (previous?.Operation != "runtimeUi.observe") throw new InvalidOperationException("FLOW_PHASE_PREDECESSOR_MISMATCH");
                ProposePhase(previous.RunId, previous.InstanceId, "observe" + continuation.ObservationRevision, "runtimeUi.observe", predecessorTicketId: previous.TicketId);
                return;
            }
            if (Kind != "input" || _inputRequested || _checkpoint?.valueVerified == true) return;
            if (continuation.PreviousPhase?.Operation != "runtimeUi.input.focus" && continuation.PreviousPhase?.Operation != "runtimeUi.input.dispatch")
                throw new FlowStepException("FLOW_PHASE_PREDECESSOR_MISMATCH", "Native input requires its original committed focus phase.");
            if (_control == null || _phaseIntent == null)
                throw new FlowStepException("RUNTIME_UI_PHASE_BINDING_STALE", "The original native input binding is unavailable.");
            // Wait within the original Step deadline. Never request a second focus for focus_set.
            bool assign = _arguments.strategy == "focus_set" || _arguments.strategy == "set";
            if (_arguments.strategy == "set" && (continuation.PreviousPhase.Operation != "runtimeUi.input.dispatch" ||
                _checkpoint.jobStatus != "awaitingInputFrame"))
                throw new InvalidOperationException("FLOW_PHASE_PREDECESSOR_MISMATCH");
            if (assign)
            {
                if (_deferredAssignmentFrame == Time.frameCount) return;
                var current = RuntimeUiAutomationService.Observe(_control);
                if (RuntimeUiAutomationService.AwaitingAssignment(current, _checkpoint.beforeObserved, _arguments.strategy == "focus_set"))
                {
                    RecordAssignmentCheck(continuation.PreviousPhase, current, true);
                    return;
                }
            }
            bool focused = assign || RuntimeUiAutomationService.IsPhasedInputFocused(_control);
            _inputRequested = focused;
            ProposePhase(continuation.PreviousPhase.RunId, continuation.PreviousPhase.InstanceId,
                "input" + continuation.ObservationRevision, focused ? "runtimeUi.input.dispatch" : "runtimeUi.input.focus",
                JsonUtility.ToJson(_phaseIntent), predecessorTicketId: continuation.PreviousPhase.TicketId);
        }
        private void DispatchClick(string runId, string instanceId, Action guard)
        {
            var click = (RuntimeUiClickCheckpoint)_checkpoint;
            click.jobStatus = "";
            click.reason = "";
            try
            {
                _checkpoint.receipt = guard == null ? RuntimeUiAutomationService.Click(_control)
                    : RuntimeUiAutomationService.DispatchPhasedClick(_control, guard, sample =>
                    {
                        click.deferredAdmission = sample;
                        click.reason = sample.reason;
                        click.jobStatus = "awaitingCanvasFrame";
                    });
            }
            catch (RuntimeUiAutomationException error) when (error.ClickEvidence != null)
            {
                var trace = error.ClickEvidence;
                click.clickFailure = trace;
                _checkpoint.reason = error.Code;
                Save(runId, instanceId);
                // Keep the original committed-phase failure classification and stack.
                throw;
            }
        }

        private void PreviewControl(bool observation)
        {
            if (!CanPreviewTarget) return;
            var target = _control.Control is UnityEngine.UIElements.VisualElement element
                ? Highlighting.HighlightTarget.RuntimeElement(_control.NativeHost as UnityEngine.UIElements.UIDocument, element, PreviewLabel)
                : Highlighting.HighlightTarget.CanvasControl(_control.Owner.transform as RectTransform, PreviewLabel);
            PreviewTargets(observation, target);
        }

        private bool Resolve(bool allowMissing)
        {
            var owner = FlowTargetService.ResolveObject(_arguments.target, _object, allowMissing);
            if (owner == null) return false;
            if (_object == null) _object = FlowTargetService.BindObject(owner);
            if (_control == null) _control = RuntimeUiAutomationService.Bind(owner, _arguments.backend, _arguments.elementName);
            return true;
        }

        private bool MultiSample => _arguments?.condition == "scrollSettled" ||
            _arguments?.backend == "uitoolkit" && (_arguments.condition == "scrollVelocityX" || _arguments.condition == "scrollVelocityY");
        private RuntimeUiToolkitScrollAdapter _toolkitScroll;
        private FlowObjectBinding _scrollBinding;
        private int _lastFrame = -1, _samples;
        private Vector2 _previous, _previousVelocity;
        private bool _previousStable;

        private FlowValue ReadScroll(out bool sampling)
        {
            sampling = false;
            var target = FlowTargetService.ResolveObject(_arguments.target, _object, true);
            if (!target) return null;
            _object ??= FlowTargetService.BindObject(target);
            var owner = target;
            if (_arguments.scrollTarget != null)
            {
                owner = FlowTargetService.ResolveObject(_arguments.scrollTarget, _scrollBinding, true);
                if (!owner) return null;
                _scrollBinding ??= FlowTargetService.BindObject(owner);
            }
            RuntimeUiScrollSample s;
            if (_arguments.backend == "uitoolkit")
            {
                if (_toolkitScroll == null)
                {
                    try
                    {
                        var list = RuntimeUiAutomationService.Bind(owner, _arguments.backend,
                            _arguments.scrollElementName ?? _arguments.elementName);
                        var child = _arguments.scrollElementName == null ? null :
                            RuntimeUiAutomationService.Bind(target, _arguments.backend, _arguments.elementName);
                        _toolkitScroll = new RuntimeUiToolkitScrollAdapter(list, child);
                    }
                    catch (RuntimeUiAutomationException ex) when (Kind == "wait" &&
                        (ex.Code == "RUNTIME_UI_ELEMENT_MISSING" || ex.Code == "RUNTIME_UI_COMPONENT_MISSING")) { return null; }
                }
                s = _toolkitScroll.Sample();
                bool needsWindow = _arguments.condition == "scrollSettled";
                if (s == null || MultiSample && !(needsWindow ? _toolkitScroll.WindowReady : _toolkitScroll.VelocityReady))
                { sampling = Kind == "wait" || MultiSample; return null; }
                _checkpoint.velocitySource = s.velocitySource;
                if (needsWindow) return FlowValue.Boolean(_toolkitScroll.Settled);
            }
            else s = RuntimeUiAutomationService.ScrollAdapter.ReadScroll(owner, _scrollBinding == null ? null : target);
            static FlowValue Numeric(float n) => FlowValue.FromJson("number", n.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            switch (_arguments.condition)
            {
                case "inViewport": return FlowValue.Boolean(s.inViewport);
                case "fullyInViewport": return FlowValue.Boolean(s.fullyInViewport);
                case "horizontalNormalizedPosition": return Numeric(s.position.x);
                case "verticalNormalizedPosition": return Numeric(s.position.y);
                case "scrollVelocityX": return Numeric(s.velocity.x);
                case "scrollVelocityY": return Numeric(s.velocity.y);
            }
            if (_lastFrame == Time.frameCount) { sampling = true; return null; }
            bool stable = _samples > 0 && (s.contentOrigin - _previous).magnitude <= .5f &&
                s.velocity.magnitude <= 1 && _previousVelocity.magnitude <= 1;
            bool settled = stable && _previousStable;
            _previousStable = stable;
            _previous = s.contentOrigin;
            _previousVelocity = s.velocity;
            _lastFrame = Time.frameCount;
            sampling = ++_samples < 3;
            return sampling ? null : FlowValue.Boolean(settled);
        }

        private void Observe(string runId, string instanceId)
        {
            RuntimeUiAutomationService.RequirePlayMode();
            RuntimeUiObservation observed = null;
            try
            {
                if (!_arguments.scrollCondition && Resolve(true)) observed = RuntimeUiAutomationService.Observe(_control);
            }
            catch (RuntimeUiAutomationException ex) when (_control == null &&
                (ex.Code == "RUNTIME_UI_ELEMENT_MISSING" || ex.Code == "RUNTIME_UI_COMPONENT_MISSING")) { }
            if (observed?.visible == true) PreviewControl(true);
            _checkpoint.observed = observed;
            _checkpoint.targetIdentity = _object;
            FlowValue actual = null;
            if (_arguments.scrollCondition)
            {
                actual = ReadScroll(out bool sampling);
                _checkpoint.targetIdentity = _object;
                if (sampling) return;
            }
            else if (_arguments.condition == "exists") actual = FlowValue.Boolean(observed?.exists == true);
            else if (observed != null)
            {
                actual = _arguments.condition switch
                {
                    "enabled" => FlowValue.Boolean(observed.enabled),
                    "visible" => FlowValue.Boolean(observed.visible),
                    "interactable" => FlowValue.Boolean(observed.interactable),
                    "focused" => FlowValue.Boolean(observed.focused),
                    "text" => observed.hasText ? FlowValue.String(observed.text) : null,
                    "value" => observed.hasValue ? observed.valueType == "string" ? FlowValue.String(observed.value)
                        : FlowValue.FromJson(observed.valueType, observed.value) : null,
                    _ => null,
                };
            }
            bool matches = actual != null && FlowValueComparer.Matches(actual, _arguments.expected, _arguments.op, _arguments.tolerance);
            _checkpoint.condition = _arguments.condition; _checkpoint.op = _arguments.op;
            _checkpoint.expected = _arguments.expected; _checkpoint.actual = actual;
            _checkpoint.tolerance = _arguments.tolerance; _checkpoint.matched = matches;
            _checkpoint.reason = matches ? "matched" : actual == null && observed == null && _arguments.condition != "exists" ? "targetMissing"
                : actual == null ? "valueUnavailable" : "comparisonMismatch";
            Save(runId, instanceId);
            if (matches)
            {
                PublishOutput(runId, instanceId, "value", actual.valueJson);
                PublishOutput(runId, instanceId, "matched", "true");
                if (_object != null) PublishOutput(runId, instanceId, "targetIdentity", JsonUtility.ToJson(_object));
                Succeed();
            }
            else if (Kind == "assert") Fail("RUNTIME_UI_ASSERT_FAILED", "The observed runtime UI condition did not match: " + _arguments.condition + ".", JsonUtility.ToJson(_checkpoint));
        }

        private void RecordInput(string runId, string instanceId)
        {
            _checkpoint.jobId = _input.jobId; _checkpoint.jobStatus = _input.status;
            _checkpoint.deadlineUtcMs = _input.deadlineUtcMs; _checkpoint.receipt = _input.receipt;
            _checkpoint.beforeValue = _input.beforeValue; _checkpoint.expectedValue = _input.expectedValue;
            _checkpoint.observedValue = _input.observedValue; _checkpoint.valueVerified = _input.valueVerified;
            _checkpoint.beforeObserved = _input.beforeObservation; _checkpoint.observed = _input.observation;
            Save(runId, instanceId);
        }
        private void Save(string runId, string instanceId)
        {
            // Ignore observation time when comparing semantic snapshots; unchanged polls never write.
            long previousObservedAt = _checkpoint.observedAtUtcMs;
            // Diagnostic frames must not force a storage write on every unchanged wait sample.
            _checkpoint.observedAtUtcMs = 0;
            var previousGeometry = _checkpoint.geometry;
            _checkpoint.geometry = null;
            string json = JsonUtility.ToJson(_checkpoint);
            _checkpoint.geometry = json == _lastCheckpoint ? previousGeometry : _checkpoint.observed?.Geometry;
            _checkpoint.observedAtUtcMs = previousObservedAt;
            if (json == _lastCheckpoint) return;
            _checkpoint.observedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(_checkpoint)); _lastCheckpoint = json;
        }
        private void PublishAction(string runId, string instanceId, RuntimeUiActionReceipt receipt)
        {
            if (receipt?.dispatched != true) throw new FlowStepException("RUNTIME_UI_DISPATCH_UNVERIFIED", "The original UI event dispatch has no successful receipt.");
            PublishOutput(runId, instanceId, "dispatched", "true");
            PublishOutput(runId, instanceId, "businessEffectVerified", "false");
            PublishOutput(runId, instanceId, "targetIdentity", JsonUtility.ToJson(_object));
        }
        public override void Cancel(string runId, string instanceId, string contextJson, string arguments)
        { if (!AcceptedExecution) RuntimeUiAutomationService.CancelInput(_input); }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        { if (!AcceptedExecution) RuntimeUiAutomationService.ReleaseInput(_input); return ResultJson("Succeeded"); }

        public FlowStepMetadata DescribeMetadata()
        {
            bool action = Kind == "click" || Kind == "input";
            string properties = "\"backend\":{\"type\":\"string\",\"enum\":[\"uitoolkit\",\"ugui\",\"tmp\"]},"
                + "\"target\":{\"type\":\"object\"},\"elementName\":{\"type\":\"string\"}";
            if (Kind == "input") properties += ",\"text\":{\"type\":\"string\"},\"mode\":{\"type\":\"string\",\"enum\":[\"replace\",\"append\"]}," + FlowTextStrategy.Schema;
            if (!action) properties += ",\"condition\":{\"type\":\"string\",\"enum\":[\"exists\",\"enabled\",\"visible\",\"interactable\",\"focused\",\"text\",\"value\",\"horizontalNormalizedPosition\",\"verticalNormalizedPosition\",\"scrollVelocityX\",\"scrollVelocityY\",\"scrollSettled\",\"inViewport\",\"fullyInViewport\"]},\"scrollTarget\":{\"type\":\"object\"},\"scrollElementName\":{\"type\":\"string\"},\"expected\":{},\"valueType\":{\"type\":\"string\"},\"op\":{\"type\":\"string\"},\"tolerance\":{\"type\":\"number\"}";
            return new FlowStepMetadata { allowedModes = new[] { "play" },
                requirements = action ? new[] { "freshEditorState", "writeAccess", "runtimeUiBackend" } : new[] { "runtimeUiBackend" },
                resourceClaims = action ? new[] { "runtimeUiInput" } : Array.Empty<string>(),
                completionKind = Kind == "click" ? "eventDispatch" : "observedResult", recoverySupport = "unsupported",
                argumentSchema = "{\"type\":\"object\",\"properties\":{" + properties + "},\"required\":[\"backend\",\"target\""
                    + (Kind == "input" ? ",\"text\"" : "") + "],\"additionalProperties\":false}",
                outputSchema = action
                    ? "{\"type\":\"object\",\"properties\":{\"dispatched\":{\"type\":\"boolean\"},\"businessEffectVerified\":{\"type\":\"boolean\"},\"targetIdentity\":{\"type\":\"object\"}},\"additionalProperties\":false}"
                    : "{\"type\":\"object\",\"properties\":{\"value\":{},\"matched\":{\"type\":\"boolean\"},\"targetIdentity\":{\"type\":\"object\"}},\"additionalProperties\":false}" };
        }
    }
}
