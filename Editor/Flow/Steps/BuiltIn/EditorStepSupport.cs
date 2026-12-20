using CodingRiver.UPilot.Flow;
using System;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal static class EditorTargetPreview
    {
        internal static Highlighting.HighlightTarget Create(UnityEditor.EditorWindow window,
            UnityEngine.UIElements.VisualElement element, WindowInputEvidence evidence, string name, string label)
        {
            if (evidence == null) return Highlighting.HighlightTarget.EditorElement(window, element ?? window.rootVisualElement, label);
            Rect? Geometry()
            {
                if (!UPilotWindowInputRegistry.TryFind(window, name, -1, out var current, out _,
                    includeNonInteractable: true) || current.controlType != evidence.controlType ||
                    current.localRect != evidence.localRect || current.windowHandle != evidence.windowHandle) return null;
                return Rect.MinMaxRect(Mathf.Max(current.localRect.xMin, current.clipRect.xMin),
                    Mathf.Max(current.localRect.yMin, current.clipRect.yMin), Mathf.Min(current.localRect.xMax, current.clipRect.xMax),
                    Mathf.Min(current.localRect.yMax, current.clipRect.yMax));
            }
            return Highlighting.HighlightTarget.WindowRect(window, Geometry, label);
        }
    }

    [Serializable]
    internal sealed class EditorStepCheckpoint
    {
        public bool intent, returned;
        public string commandId, windowHandle, condition, strategy;
        public EditorAutomationObservation observed;
        public GenericOkPayload receipt;
        public MenuExecuteResultPayload menuReceipt;
        public ModalObservationPayload modal;
        public FlowValue expected, actual;
        public string op, reason;
        public double tolerance;
        public bool matched;
        public long observedAtUtcMs;
    }

    /// <summary>Adapts one existing Editor action; polling never dispatches the action again.</summary>
    public abstract class EditorActionStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        public virtual FlowStepMetadata DescribeMetadata() => new() { argumentEncoding = "json", argumentSchema = "{\"type\":\"object\"}",  };
        protected abstract string ActionKind { get; }
        private UPilotModalObserver.Watch _watch;
        private EditorStepCheckpoint _checkpoint;
        private UPilotEditorAutomationService.PreparedTarget _preparedTarget;
        private System.Collections.Generic.IEnumerator<GenericOkPayload> _input;
        private Action _inputOwnerGuard;
        private bool _inputPending;
        [Serializable] private sealed class PhaseIntent
        { public string token, arguments, serviceLifetime, checkpointJson; }
        private PhaseIntent _phaseIntent;

        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { EditorStepArguments.Parse(arguments, ActionKind); return ValidationOk(); }
            catch (FormatException ex) { return ValidationError("STEP_EDITOR_ARGUMENT_INVALID", ex.Message); }
        }

        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            EditorStepArguments input;
            try { input = EditorStepArguments.Parse(arguments, ActionKind); }
            catch (FormatException ex) { throw new FlowStepException("STEP_EDITOR_ARGUMENT_INVALID", ex.Message, ex); }
            _checkpoint = new EditorStepCheckpoint { strategy = input.strategy, commandId = runId + ":" + instanceId };
            if (ActionKind != "menu")
            {
                var observed = UPilotEditorAutomationService.Query(input.target);
                _checkpoint.observed = observed;
                _checkpoint.windowHandle = observed.windowHandle;
                if (!string.IsNullOrEmpty(observed.errorCode))
                {
                    Save(runId, instanceId);
                    throw new FlowStepException(observed.errorCode, observed.errorMessage, observed.failure);
                }
                input.target.windowHandle = observed.windowHandle;
            }
            UPilotEditorAutomationService.RequireMutationAllowed();
            _checkpoint.intent = true;
            Save(runId, instanceId); // Durable target and intent before modal observation or the action.
            if (AcceptedExecution)
            {
                _preparedTarget = ActionKind == "menu" ? null : UPilotEditorAutomationService.PrepareBoundTarget(input.target, ActionKind == "keypress");
                if (_preparedTarget != null && CanPreviewTarget)
                    PreviewTargets(false, EditorTargetPreview.Create(_preparedTarget.window, _preparedTarget.element,
                        _preparedTarget.imgui, input.target.elementName, PreviewLabel));
                _phaseIntent = new PhaseIntent { token = _preparedTarget?.token ?? "menu", arguments = arguments,
                    serviceLifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime,
                    checkpointJson = JsonUtility.ToJson(_checkpoint) };
                ProposePhase(runId, instanceId, "dispatch", "editor.input." + ActionKind, JsonUtility.ToJson(_phaseIntent)); return;
            }
            if (ActionKind == "input" && input.strategy != "keyboard")
                throw new FlowStepException("ELEMENT_SET_UNSUPPORTED", "Whole-string input requires a committed Flow phase.");
            _watch = UPilotModalObserver.Arm(_checkpoint.commandId,
                ActionKind == "menu" ? null : UPilotEditorAutomationService.ResolveWindow(input.target));
            try
            {
                if (ActionKind == "menu")
                {
                    _checkpoint.menuReceipt = UPilotMenuService.ExecuteMenu(input.menuPath);
                    _watch.Complete(_checkpoint.menuReceipt);
                }
                else
                {
                    if (ActionKind == "keypress" || ActionKind == "scroll")
                    {
                        var window = UPilotEditorAutomationService.ResolveWindow(input.target);
                        string windowId = UPilotEntityIds.ToWireId(window).ToString();
                        _checkpoint.receipt = ActionKind == "keypress"
                            ? UPilotKeyboardService.HandleKeyboardEvent(new KeyboardEventPayload
                            {
                                windowInstanceId = windowId,
                                action = "keypress", keyCode = input.keyCode.ToString(), modifiers = input.modifiers,
                            }, "keypress", input.keyCode)
                            : new UPilotPlayInputService().HandleMouseEvent(new MouseEventPayload
                            {
                                windowInstanceId = windowId,
                                action = "scroll", button = "left", elementName = input.target.elementName, elementIndex = -1,
                                scrollDeltaX = input.scrollDeltaX, scrollDeltaY = input.scrollDeltaY,
                                modifiers = input.modifiers,
                            }, true);
                    }
                    else
                        _checkpoint.receipt = ActionKind == "click"
                            ? UPilotEditorAutomationService.Click(input.target)
                            : UPilotEditorAutomationService.Input(input.target, input.text, input.mode);
                    _watch.Complete(_checkpoint.receipt);
                }
                _checkpoint.returned = true;
            }
            catch (Exception ex)
            {
                RecordActionFailure(ex);
                throw;
            }
            _checkpoint.modal = _watch.Snapshot();
            Save(runId, instanceId);
        }

        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase.Operation == "editor.input.releaseWatch")
            {
                RequirePhase(phase, "editor.input.releaseWatch", phase.Purpose);
                if (phase.Purpose != FlowPhasePurpose.Cleanup && phase.Purpose != FlowPhasePurpose.Cancellation)
                    throw new InvalidOperationException("FLOW_COMMITTED_PHASE_MISMATCH");
                ReleaseWatch(); return;
            }
            if (phase.Operation == "editor.input.observe")
            {
                RequirePhase(phase, "editor.input.observe"); CompleteObservedAction(phase.RunId, phase.InstanceId); return;
            }
            if (phase.Operation == "editor.input.advance")
            {
                RequirePhase(phase, "editor.input.advance");
                if (!_inputPending || _preparedTarget == null || _phaseIntent == null)
                    throw new FlowStepException("STEP_EDITOR_ORIGINAL_BINDING_MISSING", "The original input continuation is unavailable; input will not be replayed.");
                AdvanceInput(phase); return;
            }
            RequirePhase(phase, "editor.input." + ActionKind);
            var intent = JsonUtility.FromJson<PhaseIntent>(phase.PayloadJson);
            if (intent == null || intent.arguments != phase.Arguments || intent.token != (_preparedTarget?.token ?? "menu")
                || ActionKind != "menu" && _preparedTarget == null)
                throw new FlowStepException("STEP_EDITOR_ORIGINAL_BINDING_MISSING", "The frozen original native binding is unavailable; the action will not be reselected.");
            _checkpoint = JsonUtility.FromJson<EditorStepCheckpoint>(intent.checkpointJson);
            var input = EditorStepArguments.Parse(intent.arguments, ActionKind);
            if (ActionKind == "input")
            {
                _phaseIntent = intent; _inputPending = true;
                AdvanceInput(phase); return;
            }
            Action guard = () => { RequireOriginalNativeContinuation(phase, intent.serviceLifetime);
                if (_preparedTarget != null) UPilotEditorAutomationService.RequireBoundTarget(_preparedTarget); };
            guard(); _watch = UPilotModalObserver.Arm(_checkpoint.commandId, _preparedTarget?.window);
            try
            {
                guard();
                if (ActionKind == "menu")
                { _checkpoint.menuReceipt = UPilotMenuService.ExecuteMenu(input.menuPath); _watch.Complete(_checkpoint.menuReceipt); }
                else
                {
                    _checkpoint.receipt = ActionKind switch
                    {
                        "click" => UPilotEditorAutomationService.ClickPrepared(_preparedTarget, guard),
                        "input" => UPilotEditorAutomationService.InputPrepared(_preparedTarget, input.text, input.mode, guard),
                        "keypress" => UPilotEditorAutomationService.KeypressPrepared(_preparedTarget, input.keyCode, input.modifiers, guard),
                        "scroll" => UPilotEditorAutomationService.ScrollPrepared(_preparedTarget, input.scrollDeltaX, input.scrollDeltaY, input.modifiers, guard),
                        _ => throw new InvalidOperationException("STEP_EDITOR_ACTION_UNSUPPORTED"),
                    };
                    _watch.Complete(_checkpoint.receipt);
                }
                _checkpoint.returned = true;
            }
            catch (Exception ex)
            { RecordActionFailure(ex); throw; }
            _checkpoint.modal = _watch.Snapshot(); Save(phase.RunId, phase.InstanceId);
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!IsRunning || AcceptedExecution) return base.Poll(runId, instanceId, contextJson, arguments);
            CompleteObservedAction(runId, instanceId);
            return base.Poll(runId, instanceId, contextJson, arguments);
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (IsRunning && _inputPending)
            {
                var prior = continuation.PreviousPhase ?? throw new InvalidOperationException("FLOW_PHASE_PREDECESSOR_MISMATCH");
                ProposePhase(prior.RunId, prior.InstanceId, "input" + continuation.ObservationRevision,
                    "editor.input.advance", predecessorTicketId: prior.TicketId); return;
            }
            if (!IsRunning || _watch?.Snapshot()?.terminal != true) return;
            var previous = continuation.PreviousPhase;
            if (previous == null) throw new InvalidOperationException("FLOW_PHASE_PREDECESSOR_MISMATCH");
            ProposePhase(previous.RunId, previous.InstanceId, "observe" + continuation.ObservationRevision, "editor.input.observe", predecessorTicketId: previous.TicketId);
        }
        private void CompleteObservedAction(string runId, string instanceId)
        {
            var modal = _watch?.Snapshot();
            if (modal == null)
                throw new FlowStepException("STEP_EDITOR_OUTCOME_UNKNOWN", "No observation exists for the original Editor action.");
            else if (modal.terminal)
            {
                _checkpoint.modal = modal;
                if (!modal.commandReturned || !_checkpoint.returned || !string.IsNullOrEmpty(modal.error))
                    throw new FlowStepException("STEP_EDITOR_OUTCOME_UNKNOWN", "The original Editor action outcome could not be confirmed. " + JsonUtility.ToJson(modal), _watch.Failure);
                else if (ActionKind == "menu" ? _checkpoint.menuReceipt?.executed != true : _checkpoint.receipt?.ok != true)
                    throw new FlowStepException("STEP_EDITOR_ACTION_FAILED", "The Editor action returned an unsuccessful receipt. " + JsonUtility.ToJson(_checkpoint));
                Save(runId, instanceId);
                Succeed();
            }
        }

        public override void Cancel(string runId, string instanceId, string contextJson, string arguments)
        {
            if (AcceptedExecution && (_watch != null || _inputPending || _input != null))
                ProposePhase(runId, instanceId, "cancelWatch", "editor.input.releaseWatch", purpose: FlowPhasePurpose.Cancellation);
            else if (!AcceptedExecution) ReleaseWatch();
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (AcceptedExecution && (_watch != null || _inputPending || _input != null))
            {
                ProposePhase(runId, instanceId, "cleanupWatch", "editor.input.releaseWatch", purpose: FlowPhasePurpose.Cleanup);
                return ResultJson("Running");
            }
            if (!AcceptedExecution) ReleaseWatch();
            return ResultJson("Succeeded");
        }
        private void AdvanceInput(FlowCommittedPhase phase)
        {
            _inputOwnerGuard = () => RequireOriginalNativeContinuation(phase, _phaseIntent.serviceLifetime);
            try
            {
                _inputOwnerGuard();
                if (_watch?.Snapshot()?.terminal == true)
                    throw new FlowStepException("STEP_EDITOR_OUTCOME_UNKNOWN", "The original input observation ended before input completed.", _watch.Failure);
                if (!UPilotEditorAutomationService.IsBoundTargetFresh(_preparedTarget))
                {
                    _preparedTarget.window.Repaint(); return;
                }
                if (_input == null)
                {
                    var arguments = EditorStepArguments.Parse(_phaseIntent.arguments, "input");
                    _watch = UPilotModalObserver.Arm(_checkpoint.commandId, _preparedTarget.window,
                        budgetMs: (int)Math.Max(1, Math.Min(30000, phase.DeadlineUtcMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())));
                    _input = UPilotEditorAutomationService.BeginPreparedInput(_preparedTarget, arguments.text, arguments.mode,
                        () => _inputOwnerGuard(), arguments.strategy);
                }
                if (!_input.MoveNext()) throw new FlowStepException("STEP_EDITOR_OUTCOME_UNKNOWN", "Input ended without an effect receipt.");
                if (_input.Current == null) { _preparedTarget.window.Repaint(); return; }
                _checkpoint.receipt = _input.Current;
                _checkpoint.returned = true; _inputPending = false;
                _input.Dispose(); _input = null;
                _watch.Complete(_checkpoint.receipt); _checkpoint.modal = _watch.Snapshot();
                Save(phase.RunId, phase.InstanceId);
            }
            catch (Exception error)
            {
                _inputPending = false;
                var failure = error.Data["layoutDiagnostic"] is string diagnostic
                    ? new FlowStepException("STEP_EDITOR_ORIGINAL_IMGUI_LAYOUT_STALE", error.Message + ": " + diagnostic, error) : error;
                RecordActionFailure(failure);
                if (ReferenceEquals(failure, error)) throw;
                throw failure;
            }
        }
        private void RecordActionFailure(Exception error)
        {
            // The executor owns failure persistence, including after the business deadline.
            // GetError supplies the local evidence; a normal checkpoint write here can mask the original error.
            try
            {
                _watch?.Complete(null, error);
                if (_checkpoint != null) _checkpoint.modal = _watch?.Snapshot();
                Fail(error is IFlowStepFailure failure ? failure.Code : "STEP_EDITOR_ACTION_FAILED",
                    error.Message, _checkpoint == null ? "" : JsonUtility.ToJson(_checkpoint));
            }
            catch (Exception diagnosticError)
            {
                FlowStepDiagnostics.Capture().Exception(diagnosticError, "记录编辑器操作失败现场时发生附加错误，commandId=" + _checkpoint?.commandId);
            }
        }
        private void ReleaseWatch()
        { _input?.Dispose(); _input = null; _inputPending = false; _inputOwnerGuard = null; _watch?.Dispose(); _watch = null; }
        private void Save(string runId, string instanceId) => SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(_checkpoint));
    }

    /// <summary>Observes an exact target without repainting, focusing or altering it.</summary>
    public abstract class EditorConditionStepBase : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        public virtual FlowStepMetadata DescribeMetadata() => new() { argumentEncoding = "json", argumentSchema = "{\"type\":\"object\"}",  };
        protected abstract bool WaitForMatch { get; }
        private EditorStepArguments _arguments;
        private string _lastCheckpoint;
        private string _lastSavedCheckpoint;
        private bool _windowWasObserved;

        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { EditorStepArguments.Parse(arguments, WaitForMatch ? "wait" : "assert"); return ValidationOk(); }
            catch (FormatException ex) { return ValidationError("STEP_EDITOR_ARGUMENT_INVALID", ex.Message); }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            try { _arguments = EditorStepArguments.Parse(arguments, WaitForMatch ? "wait" : "assert"); }
            catch (FormatException ex) { throw new FlowStepException("STEP_EDITOR_ARGUMENT_INVALID", ex.Message, ex); }
            Observe(runId, instanceId);
            if (AcceptedExecution && IsRunning) ProposePhase(runId, instanceId, "observe0", "editor.condition.observe");
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution && IsRunning) Observe(runId, instanceId);
            return base.Poll(runId, instanceId, contextJson, arguments);
        }
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "editor.condition.observe");
            if (_arguments == null || !WaitForMatch) throw new InvalidOperationException("STEP_OBSERVATION_BINDING_MISSING");
            Observe(phase.RunId, phase.InstanceId);
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning || !WaitForMatch) return;
            var previous = continuation.PreviousPhase;
            if (previous?.Operation != "editor.condition.observe") throw new InvalidOperationException("FLOW_PHASE_PREDECESSOR_MISMATCH");
            ProposePhase(previous.RunId, previous.InstanceId, "observe" + continuation.ObservationRevision, "editor.condition.observe", predecessorTicketId: previous.TicketId);
        }
        private void Observe(string runId, string instanceId)
        {
            bool observeDestruction = _windowWasObserved && !_arguments.expectedBoolean
                && (_arguments.condition == "windowExists" || _arguments.condition == "exists");
            var observed = UPilotEditorAutomationService.Query(_arguments.target, observeDestruction);
            if (observed.visible && observed.host && CanPreviewTarget)
                PreviewTargets(true, EditorTargetPreview.Create(observed.host, observed.element, observed.imgui, _arguments.target.elementName, PreviewLabel));
            _windowWasObserved |= observed.windowExists;
            if (observed.windowExists && !string.IsNullOrEmpty(observed.windowHandle)
                && string.IsNullOrEmpty(_arguments.target.windowHandle))
                _arguments.target.windowHandle = observed.windowHandle;
            bool missing = observed.errorCode == "WINDOW_NOT_FOUND" || observed.errorCode == "ELEMENT_NOT_FOUND";
            bool operationalError = !string.IsNullOrEmpty(observed.errorCode) && !missing;
            bool matches = !operationalError && Matches(_arguments, observed, missing);
            var actual = Actual(_arguments, observed);
            var evidence = new EditorStepCheckpoint
            {
                observed = observed, condition = _arguments.condition, windowHandle = _arguments.target.windowHandle,
                expected = _arguments.condition == "text" || _arguments.condition == "value"
                    ? FlowValue.String(_arguments.expectedText) : FlowValue.Boolean(_arguments.expectedBoolean),
                actual = actual, op = "eq", tolerance = 0, matched = matches,
                reason = operationalError ? "observationError" : matches ? "matched"
                    : actual == null ? missing ? "targetMissing" : "valueUnavailable" : "comparisonMismatch",
            };
            // Compare without time; unchanged conditions retain their last observed timestamp and bytes.
            string semanticCheckpoint = JsonUtility.ToJson(evidence);
            if (semanticCheckpoint != _lastCheckpoint)
            {
                evidence.observedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _lastSavedCheckpoint = JsonUtility.ToJson(evidence);
                SaveCheckpoint(runId, instanceId, _lastSavedCheckpoint);
                _lastCheckpoint = semanticCheckpoint;
            }
            if (operationalError)
            {
                throw new FlowStepException(observed.errorCode, observed.errorMessage, observed.failure);
            }
            if (matches) Succeed();
            else if (!WaitForMatch)
                Fail("STEP_EDITOR_ASSERT_FAILED", "Editor condition did not match: " + _arguments.condition + ".", _lastSavedCheckpoint);
        }
        private static FlowValue Actual(EditorStepArguments input, EditorAutomationObservation observed)
        {
            if (input.condition == "windowExists") return FlowValue.Boolean(observed.windowExists);
            if (input.condition == "exists") return FlowValue.Boolean(observed.exists);
            if (!observed.exists) return null;
            switch (input.condition)
            {
                case "enabled": return FlowValue.Boolean(observed.enabled);
                case "visible": return FlowValue.Boolean(observed.visible);
                case "interactable": return FlowValue.Boolean(observed.interactable);
                case "text": return FlowValue.String(observed.text);
                case "value": return observed.hasValue ? FlowValue.String(observed.value) : null;
                default: return null;
            }
        }
        private static bool Matches(EditorStepArguments input, EditorAutomationObservation observed, bool missing)
        {
            if (input.condition == "windowExists") return observed.windowExists == input.expectedBoolean;
            if (input.condition == "exists") return observed.exists == input.expectedBoolean;
            if (missing || !observed.exists) return false;
            switch (input.condition)
            {
                case "enabled": return observed.enabled == input.expectedBoolean;
                case "visible": return observed.visible == input.expectedBoolean;
                case "interactable": return observed.interactable == input.expectedBoolean;
                case "text": return string.Equals(observed.text, input.expectedText, StringComparison.Ordinal);
                case "value": return observed.hasValue && string.Equals(observed.value, input.expectedText, StringComparison.Ordinal);
                default: return false;
            }
        }
    }
}
