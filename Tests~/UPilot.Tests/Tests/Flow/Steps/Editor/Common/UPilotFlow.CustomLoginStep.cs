using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Yaml;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Sample business Step: two typed assignments and one explicit synthetic click on original committed phases.</summary>
    [FlowStep("sample.flow.custom_login", Subtitle = "示例：登录并验证结果", PollIntervalSeconds = 0, Description = "登录示例：使用强类型字段和显式 uitoolkit-synthetic 指针驱动完成登录。")]
    public sealed class SampleFlowCustomLoginStep : FlowPhasedStepBase, IFlowPhaseContinuationStep, IFlowStepMetadataProvider
    {
        private const string Prefix = "sample.flow.login.";
        private string _runId, _instanceId, _arguments, _lifetime, _bindingToken;
        private FlowUiSelector _usernameSelector, _passwordSelector, _buttonSelector;
        private string _username, _password;
        private FlowUiRootBinding _root;
        private VisualElement _usernameTarget, _passwordTarget, _buttonTarget;
        private FlowUiValueBinding _usernameValue, _passwordValue;
        private FlowUiPointerBinding _pointer;
        private bool _usernameVerified, _passwordVerified, _frozen, _cleanupReported;
        [Serializable] private sealed class Intent { public string bindingToken, serviceLifetime, driver; }
        [Serializable] private sealed class Receipt
        {
            public string bindingToken, operationId, ticketId, phase, driver;
            public bool usernameDispatched, usernameVerified, passwordDispatched, passwordVerified, pointerReleaseUnverified;
            public int downReceipts, upReceipts, clickReceipts;
        }
        public FlowStepMetadata DescribeMetadata() => new FlowStepMetadata {
            argumentEncoding = "json", recoverySupport = "unsupported",
            argumentSchema = "{\"type\":\"object\",\"properties\":{\"contract\":{\"type\":\"string\"},\"actionKey\":{\"type\":\"string\"},\"displayName\":{\"type\":\"string\"},\"parameters\":{\"type\":\"object\"}},\"required\":[\"contract\",\"actionKey\",\"displayName\",\"parameters\"],\"additionalProperties\":false}"
        };
        private static IDictionary Map(object value, params string[] allowed)
        {
            if (value is not IDictionary map) throw new FormatException("SAMPLE_LOGIN_OBJECT_REQUIRED");
            foreach (DictionaryEntry field in map)
                if (field.Key is not string key || !allowed.Contains(key, StringComparer.Ordinal))
                    throw new FormatException("SAMPLE_LOGIN_FIELD_UNSUPPORTED");
            return map;
        }
        private static string Text(IDictionary map, string key, bool nonempty = true)
        {
            if (!map.Contains(key) || map[key] is not string text || nonempty && string.IsNullOrWhiteSpace(text))
                throw new FormatException("SAMPLE_LOGIN_STRING_REQUIRED:" + key);
            return text;
        }
        private static (FlowUiSelector user, FlowUiSelector password, FlowUiSelector button, string userValue, string passwordValue) Parse(string arguments)
        {
            var envelope = Map(new FlowYamlCodec().DeserializeObject(arguments), "contract", "actionKey", "displayName", "parameters");
            if (Text(envelope, "contract") != "upilot.flow.ui-action/1" || Text(envelope, "actionKey") != "flow.ui.action/custom_login")
                throw new FormatException("SAMPLE_LOGIN_CONTRACT_MISMATCH");
            Text(envelope, "displayName", false);
            var fields = Map(envelope["parameters"], "username_selector", "password_selector", "button_selector", "username", "password", "timeout");
            foreach (DictionaryEntry field in fields)
                if (field.Value is not string) throw new FormatException("SAMPLE_LOGIN_STRING_FIELDS_REQUIRED");
            return (new FlowUiSelector(Text(fields, "username_selector")), new FlowUiSelector(Text(fields, "password_selector")),
                new FlowUiSelector(Text(fields, "button_selector")), Text(fields, "username", false), Text(fields, "password", false));
        }
        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { Parse(arguments); return ValidationOk(); }
            catch (Exception error)
            {
                // Parser diagnostics may contain user values. Preserve stack/type without copying unsafe messages.
                Debug.LogError("[UPilot Flow] Sample login arguments rejected: " + error.GetType().FullName + "\n" + error.StackTrace);
                return ValidationError("SAMPLE_LOGIN_ARGUMENT_INVALID", "The sample login envelope or selectors are invalid; parameter values are omitted.");
            }
        }
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("FLOW_UI_PHASE_ONE_EXECUTION_REQUIRED");
            var parsed = Parse(arguments); _usernameSelector = parsed.user; _passwordSelector = parsed.password; _buttonSelector = parsed.button;
            _username = parsed.userValue; _password = parsed.passwordValue;
            _runId = runId; _instanceId = instanceId; _arguments = arguments;
            _lifetime = FlowExecutionService.CurrentFlowServiceLifetime; _bindingToken = Guid.NewGuid().ToString("N");
            _root = new FlowUiRootBinding(FlowExecutionService.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            Propose("initial", "");
        }
        private void RequireBinding(string runId, string instanceId, string contextJson)
        {
            if (_root == null || _runId != runId || _instanceId != instanceId) throw new InvalidOperationException("SAMPLE_LOGIN_ORIGINAL_BINDING_MISSING");
            _root.RequireCurrent(FlowExecutionService.ResolveReadyFlowUiRoot(runId, instanceId, contextJson));
            foreach (var target in new[] { _usernameTarget, _passwordTarget, _buttonTarget })
                if (target != null) { _root.RequireTarget(target); if (!ElementVisibilityEvaluator.IsVisible(target) || !target.enabledInHierarchy) throw new InvalidOperationException("SAMPLE_LOGIN_TARGET_CHANGED"); }
        }
        private void Prepare()
        {
            if (_usernameValue != null) return;
            var user = FlowUiSelector.Unique(_usernameSelector.Find(_root));
            var password = FlowUiSelector.Unique(_passwordSelector.Find(_root));
            var button = FlowUiSelector.Unique(_buttonSelector.Find(_root));
            if (!ElementVisibilityEvaluator.IsVisible(user) || !ElementVisibilityEvaluator.IsVisible(password) || !ElementVisibilityEvaluator.IsVisible(button)) return;
            if (ReferenceEquals(user, password) || ReferenceEquals(user, button) || ReferenceEquals(password, button)) throw new InvalidOperationException("SAMPLE_LOGIN_DISTINCT_TARGETS_REQUIRED");
            if (user.GetType() != typeof(TextField) || password.GetType() != typeof(TextField) || button.GetType() != typeof(Button)) throw new NotSupportedException("SAMPLE_LOGIN_EXACT_BUILTIN_TARGETS_REQUIRED");
            _root.RequireTarget(user); _root.RequireTarget(password); _root.RequireTarget(button);
            var userValue = FlowUiValueBinding.Freeze(user, "type_text_fast", new Dictionary<string, string> { ["value"] = _username });
            var passwordValue = FlowUiValueBinding.Freeze(password, "type_text_fast", new Dictionary<string, string> { ["value"] = _password });
            _usernameTarget = user; _passwordTarget = password; _buttonTarget = button; _usernameValue = userValue; _passwordValue = passwordValue;
        }
        private string NextPhase() => _usernameValue == null ? "prepare" : !_usernameValue.Dispatched ? "username-set"
            : !_usernameVerified ? "username-readback" : !_passwordValue.Dispatched ? "password-set"
            : !_passwordVerified ? "password-readback" : _pointer == null ? "pointer-prepare" : "pointer-" + _pointer.NextKind;
        private void Propose(string key, string predecessor) => ProposePhase(_runId, _instanceId, key, Prefix + NextPhase(),
            JsonUtility.ToJson(new Intent { bindingToken = _bindingToken, serviceLifetime = _lifetime, driver = "uitoolkit-synthetic" }), predecessorTicketId: predecessor);
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            if (phase == null) throw new ArgumentNullException(nameof(phase));
            RequirePhase(phase, phase.Operation);
            if (_frozen || phase.Arguments != _arguments) throw new InvalidOperationException("SAMPLE_LOGIN_CONTINUATION_FROZEN_OR_STALE");
            Exception originalError = null;
            try
            {
                var intent = JsonUtility.FromJson<Intent>(phase.PayloadJson);
                if (intent == null || intent.bindingToken != _bindingToken || intent.serviceLifetime != _lifetime || intent.driver != "uitoolkit-synthetic")
                    throw new InvalidOperationException("SAMPLE_LOGIN_PHASE_BINDING_STALE");
                void Guard() { RequireOriginalNativeContinuation(phase, _lifetime); RequireBinding(phase.RunId, phase.InstanceId, phase.ContextJson); }
                Guard(); string next = NextPhase(); RequirePhase(phase, Prefix + next);
                switch (next)
                {
                    case "prepare": Prepare(); break;
                    case "username-set": _usernameValue.ApplyOnce(Guard); break;
                    case "username-readback":
                        Guard(); _usernameVerified = _usernameValue.MatchesExpected(); Guard();
                        if (!_usernameVerified) throw new InvalidOperationException("SAMPLE_LOGIN_USERNAME_READBACK_UNVERIFIED"); break;
                    case "password-set": _passwordValue.ApplyOnce(Guard); break;
                    case "password-readback":
                        Guard(); _passwordVerified = _passwordValue.MatchesExpected(); Guard();
                        if (!_passwordVerified) throw new InvalidOperationException("SAMPLE_LOGIN_PASSWORD_READBACK_UNVERIFIED"); break;
                    case "pointer-prepare": _pointer = new FlowUiPointerBinding(_buttonTarget, 0, EventModifiers.None, 1); break;
                    case "pointer-focus": _pointer.FocusOnce(Guard); break;
                    case "pointer-down": _pointer.DispatchOnce("down", Guard); break;
                    case "pointer-up": _pointer.DispatchOnce("up", Guard); break;
                    case "pointer-observe":
                        Guard(); bool complete = _pointer.ObserveComplete(); Guard();
                        if (!complete) throw new InvalidOperationException("SAMPLE_LOGIN_POINTER_READBACK_UNVERIFIED");
                        Succeed(); break;
                    default: throw new InvalidOperationException("SAMPLE_LOGIN_PHASE_UNSUPPORTED");
                }
            }
            catch (Exception error) { originalError = error; _frozen = true; throw; }
            finally
            {
                try { SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(new Receipt {
                    bindingToken = _bindingToken, operationId = phase.OperationId, ticketId = phase.TicketId, phase = phase.Operation, driver = "uitoolkit-synthetic",
                    usernameDispatched = _usernameValue?.Dispatched == true, usernameVerified = _usernameVerified,
                    passwordDispatched = _passwordValue?.Dispatched == true, passwordVerified = _passwordVerified,
                    pointerReleaseUnverified = _pointer?.PointerMayBeActive == true,
                    downReceipts = _pointer?.PointerDownReceipts ?? 0, upReceipts = _pointer?.PointerUpReceipts ?? 0, clickReceipts = _pointer?.ClickReceipts ?? 0 })); }
                catch (Exception checkpointError) when (originalError != null) { Debug.LogException(checkpointError); }
            }
        }
        public void PlanNextPhase(FlowPhaseContinuation continuation)
        {
            if (!IsRunning || _frozen) return;
            var previous = continuation?.PreviousPhase;
            if (previous == null || previous.RunId != _runId || previous.InstanceId != _instanceId || continuation.Arguments != _arguments
                || !previous.Operation.StartsWith(Prefix, StringComparison.Ordinal)) throw new InvalidOperationException("SAMPLE_LOGIN_PREDECESSOR_MISMATCH");
            Propose("login" + continuation.ObservationRevision, previous.TicketId);
        }
        public override void Cancel(string runId, string instanceId, string contextJson, string arguments) { _frozen = true; }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (_usernameValue?.Dispatched == true && !_usernameVerified || _passwordValue?.Dispatched == true && !_passwordVerified || _pointer?.PointerMayBeActive == true)
            {
                if (!_cleanupReported) { _cleanupReported = true; Debug.LogError("[UPilot Flow] Sample login has an unverified typed assignment or pointer release; cleanup dispatches no remaining business effects."); }
                return ResultJson("Failed", "SAMPLE_LOGIN_MUTATION_OR_POINTER_RELEASE_UNVERIFIED");
            }
            return base.Cleanup(runId, instanceId, contextJson, arguments);
        }
    }
}
