#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Acceptance
{
    // Fixture observations only. SessionState survives a real domain reload and never drives UPilot state.
    public static class UPilotRuntimeInputReloadAcceptance
    {
        internal static readonly string Domain = Guid.NewGuid().ToString("N");
        internal static string Key(string runId) => "UPilot.Acceptance.PendingInputReload." + runId;
        internal static FlowStepRecord InputRecord(string runId, string occurrence)
        {
            var run = JsonUtility.FromJson<CaseEnvelope>(FlowExecutionService.StateJson(runId)).domain;
            if (run == null || run.runId != runId) throw new InvalidOperationException("ACCEPTANCE_PENDING_INPUT_RUN_MISMATCH");
            return run.steps.Single(item => item.instanceId == occurrence);
        }
        internal static PendingInputReloadEvidence Read(string runId)
        {
            string json = SessionState.GetString(Key(runId), "");
            if (string.IsNullOrEmpty(json)) throw new InvalidOperationException("ACCEPTANCE_PENDING_INPUT_RECORD_MISSING");
            var record = Newtonsoft.Json.Linq.JObject.Parse(json, new Newtonsoft.Json.Linq.JsonLoadSettings
                { DuplicatePropertyNameHandling = Newtonsoft.Json.Linq.DuplicatePropertyNameHandling.Error });
            void Require(string name, Newtonsoft.Json.Linq.JTokenType type)
            {
                if (!record.TryGetValue(name, StringComparison.Ordinal, out var token) || token.Type != type)
                    throw new FormatException("ACCEPTANCE_PENDING_INPUT_RECORD_INVALID: " + name);
            }
            foreach (string name in new[] { "runId", "beforeDomain" }) Require(name, Newtonsoft.Json.Linq.JTokenType.String);
            foreach (string name in new[] { "inputDeadlineUtcMs", "processId", "afterProcessId", "requestCount", "originalFocusCallbacks",
                "originalKeyCallbacks", "replacementFocusCallbacks", "replacementKeyCallbacks", "beforeFrame", "afterFrame", "replacementPreparedFrame" })
                Require(name, Newtonsoft.Json.Linq.JTokenType.Integer);
            foreach (string name in new[] { "pendingObserved", "dispatchStarted", "originalSequenceNotResumed", "replacementTextUnchanged" })
                Require(name, Newtonsoft.Json.Linq.JTokenType.Boolean);
            var result = JsonUtility.FromJson<PendingInputReloadEvidence>(json);
            if (result == null || result.runId != runId) throw new InvalidOperationException("ACCEPTANCE_PENDING_INPUT_IDENTITY_INVALID");
            return result;
        }
        internal static void Save(PendingInputReloadEvidence evidence) =>
            SessionState.SetString(Key(evidence.runId), JsonUtility.ToJson(evidence));


        // Explicit, one-test exception only; composing this plan never writes preferences.
        public static string BuildWithTemporaryCompilationPolicyPlanJson()
        {
            var plan = BuildDefinition();
            var items = plan.steps.ToList();
            FlowStepItem Policy(string id, string step, string phase) => new FlowStepItem {
                instanceId = id, stepId = step, phase = phase,
                arguments = "{\"temporaryCompilationPolicyOptIn\":true}",
                timeoutSeconds = 15, cleanupTimeoutSeconds = 10, pollIntervalSeconds = .1 };
            items.Insert(0, Policy("policy-prepare", "acceptance.runtime_input_reload_policy_prepare", "Normal"));
            items.Insert(items.FindIndex(item => item.phase == "Finally"),
                Policy("policy-restore", "acceptance.runtime_input_reload_policy_restore", "Finally"));
            plan.steps = items.ToArray();
            return FlowAcceptancePlans.Build(plan);
        }

        public static string GetTemporaryCompilationPolicyDiagnosticJson(string runId) =>
            TemporaryCompilationPolicy.Diagnostic(runId);

        // Separately authorized recovery of this owned setting only; no Step callbacks are replayed.
        public static string RestoreOwnedTemporaryCompilationPolicy(string runId, string ownerToken)
        {
            try { return JsonUtility.ToJson(TemporaryCompilationPolicy.Restore(runId, ownerToken, "Emergency", null)); }
            catch (Exception ex) { Debug.LogException(ex); throw; }
        }

        public static string BuildPlanJson() => FlowAcceptancePlans.Build(BuildDefinition());
        private static FlowStepPlan BuildDefinition()
        {
            var target = "{\"instanceId\":\"unused\"}"; // The actual hierarchy is frozen without looking up a future fixture.
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().path;
            if (string.IsNullOrEmpty(scene) || !(scene.StartsWith("Assets/", StringComparison.Ordinal) || scene.StartsWith("Packages/io.github.codingriver.upilot.tests/", StringComparison.Ordinal)))
                throw new InvalidOperationException("A saved canonical acceptance scene is required.");
            target = Newtonsoft.Json.JsonConvert.SerializeObject(new { scenePath = scene,
                hierarchy = new[] { UPilotRuntimeUiFixtureOwner.RootName } });
            FlowStepItem Item(string id, string step, string args = "", string phase = "Normal", double seconds = 30) =>
                new FlowStepItem { instanceId = id, stepId = step, arguments = FlowAcceptancePlans.Arguments(step, args), phase = phase,
                    timeoutSeconds = seconds, cleanupTimeoutSeconds = 10, pollIntervalSeconds = .1 };
            string ui = "{\"backend\":\"uitoolkit\",\"target\":" + target + ",\"elementName\":\"input\"";
            return new FlowStepPlan { steps = new[]
            {
                Item("play", "upilot.enter_play_mode", seconds:180),
                Item("prepare", "acceptance.runtime_ui_prepare", "uitoolkit"),
                Item("ready", "upilot.runtime_ui_wait", ui + ",\"condition\":\"interactable\"}"),
                Item("arm", "acceptance.runtime_input_reload_arm"),
                Item("input-pending", "upilot.runtime_ui_input", ui + ",\"text\":\"must-never-replay\"}", seconds:90),
                Item("verify", "acceptance.runtime_input_reload_verify", phase:"Finally"),
                Item("cleanup", "acceptance.runtime_ui_cleanup", "uitoolkit", "Finally"),
                Item("edit", "upilot.enter_edit_mode", phase:"Finally", seconds:180),
            } };
        }
    }

    [Serializable] internal sealed class CaseEnvelope { public FlowStepRun domain; }
    [Serializable] internal sealed class PendingInputReloadEvidence
    {
        public string runId, operationId, inputInstanceId, sequenceId, beforeDomain, afterDomain;
        public long inputDeadlineUtcMs;
        public int processId, afterProcessId, requestCount, originalFocusCallbacks, originalKeyCallbacks,
            replacementFocusCallbacks, replacementKeyCallbacks, beforeFrame, afterFrame, replacementPreparedFrame;
        public bool pendingObserved, dispatchStarted, originalSequenceNotResumed, replacementTextUnchanged;
    }

    [FlowStep("acceptance.runtime_input_reload_arm", Subtitle = "准备输入期间重载验证", Description = "保持真实原生焦点等待门，仅在原始输入已挂起后请求一次 Domain Reload。")]
    public sealed class PendingInputReloadArmStep : AcceptanceCommittedStepBase
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            var owners = UPilotRuntimeUiAutomationAcceptance.Owned(runId);
            if (owners.Length != 1 || owners[0].Backend != "uitoolkit")
                throw new InvalidOperationException("ACCEPTANCE_PENDING_INPUT_FIXTURE_MISSING");
            var root = owners[0].GetComponent<UIDocument>().rootVisualElement;
            var input = root.Q<TextField>("input");
            if (input == null) throw new InvalidOperationException("ACCEPTANCE_PENDING_INPUT_CONTROL_MISSING");
            var other = new TextField { name = "reload-focus-gate", value = "other-original" };
            other.style.position = Position.Absolute; other.style.left = 10; other.style.top = 250;
            other.style.width = 300; other.style.height = 40; root.Add(other);
            var evidence = new PendingInputReloadEvidence { runId = runId,
                beforeDomain = UPilotRuntimeInputReloadAcceptance.Domain,
                operationId = JsonUtility.FromJson<CaseEnvelope>(FlowExecutionService.StateJson(runId)).domain.operationId,
                processId = System.Diagnostics.Process.GetCurrentProcess().Id };
            UPilotRuntimeInputReloadAcceptance.Save(evidence);
            input.RegisterCallback<KeyDownEvent>(_ =>
            {
                var current = UPilotRuntimeInputReloadAcceptance.Read(runId);
                current.originalKeyCallbacks++; UPilotRuntimeInputReloadAcceptance.Save(current);
            }, TrickleDown.TrickleDown);
            input.RegisterCallback<FocusInEvent>(_ =>
            {
                var current = UPilotRuntimeInputReloadAcceptance.Read(runId);
                current.originalFocusCallbacks++; UPilotRuntimeInputReloadAcceptance.Save(current);
                other.Focus(); // Actual native focus remains unavailable to the accepted input sequence.
                if (current.originalFocusCallbacks != 1) return;
                EditorApplication.delayCall += () =>
                {
                    var before = UPilotRuntimeInputReloadAcceptance.Read(runId);
                    string occurrence = FlowAcceptancePlans.Instance(runId, before.operationId, "input-pending");
                    var record = UPilotRuntimeInputReloadAcceptance.InputRecord(runId, occurrence);
                    var checkpoint = Newtonsoft.Json.Linq.JObject.Parse(record.checkpointJson);
                    long deadline = checkpoint.Value<long>("deadlineUtcMs");
                    if (record.stage != "Executing" || record.error != null
                        || checkpoint.Value<int>("plannedInputEvents") <= 0 || checkpoint.Value<int>("appliedInputEvents") != 0
                        || deadline <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() || before.originalKeyCallbacks != 0)
                    {
                        Debug.LogError("ACCEPTANCE_PENDING_INPUT_NOT_SUSPENDED: the original phase is not pending; no reload requested.");
                        return;
                    }
                    if (input.value != "original" || input.focusController.focusedElement is VisualElement focused
                        && (ReferenceEquals(focused, input) || input.Contains(focused)))
                    {
                        Debug.LogError("ACCEPTANCE_PENDING_INPUT_GATE_NOT_HELD: no reload requested.");
                        return;
                    }
                    before.pendingObserved = true; before.dispatchStarted = false;
                    before.inputInstanceId = occurrence; before.sequenceId = runId + ":" + occurrence; before.inputDeadlineUtcMs = deadline;
                    before.beforeFrame = Time.frameCount; before.requestCount++;
                    UPilotRuntimeInputReloadAcceptance.Save(before); // Persist proof before the one reload request.
                    EditorUtility.RequestScriptReload();
                };
            });
            Succeed();
        }
    }

    [FlowStep("acceptance.runtime_input_reload_verify", Subtitle = "验证输入重载恢复结果", Description = "在真实 Domain Reload 后观察被中断的原始输入和底层回调计数。")]
    public sealed class PendingInputReloadVerifyStep : AcceptanceCommittedStepBase
    {
        private TextField _replacement;
        private int _preparedFrame;
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            var evidence = UPilotRuntimeInputReloadAcceptance.Read(runId);
            if (!evidence.pendingObserved || evidence.dispatchStarted || evidence.requestCount != 1
                || (evidence.originalFocusCallbacks < 1 || evidence.originalFocusCallbacks > 4) || evidence.originalKeyCallbacks != 0
                || evidence.beforeDomain == UPilotRuntimeInputReloadAcceptance.Domain
                || evidence.processId != System.Diagnostics.Process.GetCurrentProcess().Id
                || string.IsNullOrEmpty(evidence.inputInstanceId) || evidence.sequenceId != runId + ":" + evidence.inputInstanceId)
                throw new InvalidOperationException("ACCEPTANCE_PENDING_INPUT_RELOAD_UNVERIFIED");
            var owners = UPilotRuntimeUiAutomationAcceptance.Owned(runId);
            if (owners.Length != 1) throw new InvalidOperationException("ACCEPTANCE_PENDING_INPUT_FIXTURE_MISSING");
            var root = owners[0].GetComponent<UIDocument>().rootVisualElement;
            root.Clear();
            _replacement = new TextField { name = "input", value = "replacement-original" };
            _replacement.style.position = Position.Absolute; _replacement.style.left = 10; _replacement.style.top = 10;
            _replacement.style.width = 300; _replacement.style.height = 40; root.Add(_replacement);
            _replacement.RegisterCallback<FocusInEvent>(_ =>
            {
                var current = UPilotRuntimeInputReloadAcceptance.Read(runId);
                current.replacementFocusCallbacks++; UPilotRuntimeInputReloadAcceptance.Save(current);
            });
            _replacement.RegisterCallback<KeyDownEvent>(_ =>
            {
                var current = UPilotRuntimeInputReloadAcceptance.Read(runId);
                current.replacementKeyCallbacks++; UPilotRuntimeInputReloadAcceptance.Save(current);
            }, TrickleDown.TrickleDown);
            _preparedFrame = Time.frameCount;
            evidence.replacementPreparedFrame = _preparedFrame;
            evidence.afterProcessId = System.Diagnostics.Process.GetCurrentProcess().Id;
            UPilotRuntimeInputReloadAcceptance.Save(evidence);
        }
        protected override bool ObservationReady(string runId, string instanceId, string contextJson, string arguments) => Time.frameCount >= _preparedFrame + 3;
        protected override void ApplyObservation(string runId, string instanceId, string contextJson, string arguments)
        {
            if (IsRunning && Time.frameCount >= _preparedFrame + 3)
            {
                var evidence = UPilotRuntimeInputReloadAcceptance.Read(runId);
                evidence.afterDomain = UPilotRuntimeInputReloadAcceptance.Domain;
                evidence.afterFrame = Time.frameCount;
                var original = UPilotRuntimeInputReloadAcceptance.InputRecord(runId, evidence.inputInstanceId);
                evidence.originalSequenceNotResumed = original.stage == "Completed" && original.error != null
                    && original.outcome != FlowStepStatus.Succeeded && original.outcome != FlowStepStatus.SucceededWithWarnings;
                evidence.replacementTextUnchanged = _replacement != null && _replacement.value == "replacement-original";
                string json = JsonUtility.ToJson(evidence);
                SaveCheckpoint(runId, instanceId, json);
                WriteJsonArtifact(runId, instanceId, "pending-input-real-reload", "pending-input-real-reload.json", json);
                if (!evidence.originalSequenceNotResumed || !evidence.replacementTextUnchanged
                    || evidence.replacementFocusCallbacks != 0 || evidence.replacementKeyCallbacks != 0
                    || (evidence.originalFocusCallbacks < 1 || evidence.originalFocusCallbacks > 4) || evidence.originalKeyCallbacks != 0 || evidence.requestCount != 1)
                    Fail("ACCEPTANCE_PENDING_INPUT_REPLAYED", "The interrupted input affected its original or rebuilt target.", json);
                else { SessionState.EraseString(UPilotRuntimeInputReloadAcceptance.Key(runId)); Succeed(); }
            }
        }
    }

    [Serializable] internal sealed class TemporaryCompilationPolicyEvidence
    {
        public int version = 1, processId, originalValue, requestedValue, preparedValue, restoredValue;
        public string runId, ownerInstanceId, ownerOccurrenceId, ownerToken, key, restoreMethod = "";
        public bool originalKeyExists, intentPersisted, writeIntent, writeAttempted, writeReturned,
            preparedKeyExists, preparedVerified, restoreIntent, restoreAttempted, restoreReturned,
            restoredKeyExists, restoredVerified;
    }

    internal static class TemporaryCompilationPolicy
    {
        internal const string Preference = "ScriptCompilationDuringPlay";
        private static string Key(string runId) => "UPilot.Acceptance.PendingReloadPolicy." + runId;
        private static int Pid => System.Diagnostics.Process.GetCurrentProcess().Id;
        private static int Value => EditorPrefs.GetInt(Preference, int.MinValue);
        private static void Save(TemporaryCompilationPolicyEvidence value) =>
            SessionState.SetString(Key(value.runId), JsonUtility.ToJson(value));
        internal static void ValidateOptIn(string arguments)
        {
            var json = Newtonsoft.Json.Linq.JObject.Parse(arguments, new Newtonsoft.Json.Linq.JsonLoadSettings {
                DuplicatePropertyNameHandling = Newtonsoft.Json.Linq.DuplicatePropertyNameHandling.Error });
            if (json.Count != 1 || json["temporaryCompilationPolicyOptIn"]?.Type != Newtonsoft.Json.Linq.JTokenType.Boolean
                || (bool)json["temporaryCompilationPolicyOptIn"] != true)
                throw new FormatException("ACCEPTANCE_POLICY_EXPLICIT_OPT_IN_REQUIRED");
        }
        internal static TemporaryCompilationPolicyEvidence Read(string runId)
        {
            string text = SessionState.GetString(Key(runId), "");
            if (string.IsNullOrEmpty(text)) throw new InvalidOperationException("ACCEPTANCE_POLICY_RECORD_MISSING");
            var json = Newtonsoft.Json.Linq.JObject.Parse(text, new Newtonsoft.Json.Linq.JsonLoadSettings {
                DuplicatePropertyNameHandling = Newtonsoft.Json.Linq.DuplicatePropertyNameHandling.Error });
            void Require(string name, Newtonsoft.Json.Linq.JTokenType kind)
            { if (!json.TryGetValue(name, StringComparison.Ordinal, out var value) || value.Type != kind)
                    throw new FormatException("ACCEPTANCE_POLICY_RECORD_INVALID: " + name); }
            foreach (string name in new[] { "version", "processId", "originalValue", "requestedValue", "preparedValue", "restoredValue" })
                Require(name, Newtonsoft.Json.Linq.JTokenType.Integer);
            foreach (string name in new[] { "runId", "ownerInstanceId", "ownerToken", "key", "restoreMethod" })
                Require(name, Newtonsoft.Json.Linq.JTokenType.String);
            foreach (string name in new[] { "originalKeyExists", "intentPersisted", "writeIntent", "writeAttempted", "writeReturned",
                "preparedKeyExists", "preparedVerified", "restoreIntent", "restoreAttempted", "restoreReturned", "restoredKeyExists", "restoredVerified" })
                Require(name, Newtonsoft.Json.Linq.JTokenType.Boolean);
            var result = JsonUtility.FromJson<TemporaryCompilationPolicyEvidence>(text);
            if (result.version != 1 || result.runId != runId || result.ownerInstanceId != "policy-prepare"
                || result.processId != Pid || result.key != Preference || result.requestedValue != 0 || !result.intentPersisted
                || !Guid.TryParseExact(result.ownerToken, "N", out _) || result.writeIntent != (!result.originalKeyExists || result.originalValue != 0)
                || result.originalKeyExists && (result.originalValue < 0 || result.originalValue > 2))
                throw new InvalidOperationException("ACCEPTANCE_POLICY_OWNER_INVALID");
            return result;
        }
        private static bool BaselineMatches(TemporaryCompilationPolicyEvidence value) =>
            EditorPrefs.HasKey(Preference) == value.originalKeyExists && (!value.originalKeyExists || Value == value.originalValue);
        private static bool RequestedMatches() => EditorPrefs.HasKey(Preference) && Value == 0;

        internal static TemporaryCompilationPolicyEvidence Prepare(string runId, string instanceId,
            Action<TemporaryCompilationPolicyEvidence, string> persist)
        {
            UPilotEditorAutomationService.RequireMutationAllowed();
            if (EditorApplication.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isCompiling || EditorApplication.isUpdating)
                throw new InvalidOperationException("ACCEPTANCE_POLICY_STABLE_EDIT_REQUIRED");
            if (!SessionState.GetBool("CodingRiver.UPilot.UnityConfiguration.Attempted", false))
                throw new InvalidOperationException("ACCEPTANCE_POLICY_STARTUP_CONFIGURATION_NOT_ATTEMPTED");
            // Flow v2 calls the Step with the occurrence ID, not the authored node name.
            const string node = "policy-prepare";
            var operation = JsonUtility.FromJson<CaseEnvelope>(FlowExecutionService.StateJson(runId)).domain.operationId;
            if (instanceId != FlowAcceptancePlans.Instance(runId, operation, node))
                throw new InvalidOperationException("ACCEPTANCE_POLICY_OWNER_INVALID");
            if (!string.IsNullOrEmpty(SessionState.GetString(Key(runId), "")))
                throw new InvalidOperationException("ACCEPTANCE_POLICY_OWNER_ALREADY_EXISTS");
            bool exists = EditorPrefs.HasKey(Preference); int original = exists ? Value : 0;
            if (exists && (original < 0 || original > 2)) throw new InvalidOperationException("ACCEPTANCE_POLICY_BASELINE_INVALID");
            var value = new TemporaryCompilationPolicyEvidence { runId = runId, ownerInstanceId = node, ownerOccurrenceId = instanceId,
                ownerToken = Guid.NewGuid().ToString("N"), processId = Pid, key = Preference,
                originalKeyExists = exists, originalValue = original, requestedValue = 0,
                intentPersisted = true, writeIntent = !exists || original != 0 };
            Save(value); persist(value, "baseline"); // Original presence/value and ownership survive Reload BEFORE any write.
            if (!BaselineMatches(value)) throw new InvalidOperationException("ACCEPTANCE_POLICY_BASELINE_CHANGED");
            if (value.writeIntent)
            {
                value.writeAttempted = true; Save(value); persist(value, "dispatch");
                EditorPrefs.SetInt(Preference, 0); // Never repeats after an uncertain return or Reload.
                value.writeReturned = true; Save(value);
            }
            value.preparedKeyExists = EditorPrefs.HasKey(Preference); value.preparedValue = value.preparedKeyExists ? Value : 0;
            if (!value.preparedKeyExists || value.preparedValue != 0) throw new InvalidOperationException("ACCEPTANCE_POLICY_PREPARE_UNVERIFIED");
            value.preparedVerified = true; Save(value); persist(value, "prepared");
            return value;
        }

        internal static TemporaryCompilationPolicyEvidence Restore(string runId, string ownerToken, string method,
            Action<TemporaryCompilationPolicyEvidence, string> persist)
        {
            UPilotEditorAutomationService.RequireMutationAllowed();
            var value = Read(runId);
            if (value.ownerToken != ownerToken || method != "Finally" && method != "Emergency")
                throw new InvalidOperationException("ACCEPTANCE_POLICY_RESTORE_OWNER_INVALID");
            if (value.restoredVerified)
            {
                if (!BaselineMatches(value)) throw new InvalidOperationException("ACCEPTANCE_POLICY_RESTORE_CONFLICT");
                return value; // A repeated explicit observation never writes again.
            }
            // A dispatch marker is required before adopting a matching temporary value as this run's write.
            bool mustRestore = !BaselineMatches(value);
            if (mustRestore && (!value.writeAttempted || !RequestedMatches()))
                throw new InvalidOperationException("ACCEPTANCE_POLICY_RESTORE_CONFLICT");
            value.restoreMethod = method; value.restoreIntent = true; Save(value);
            if (mustRestore)
            {
                value.restoreAttempted = true; Save(value);
                if (value.originalKeyExists) EditorPrefs.SetInt(Preference, value.originalValue);
                else EditorPrefs.DeleteKey(Preference);
                value.restoreReturned = true; Save(value);
            }
            value.restoredKeyExists = EditorPrefs.HasKey(Preference); value.restoredValue = value.restoredKeyExists ? Value : 0;
            if (!BaselineMatches(value)) throw new InvalidOperationException("ACCEPTANCE_POLICY_RESTORE_UNVERIFIED");
            value.restoredVerified = true; Save(value); persist?.Invoke(value, "restoration");
            return value;
        }

        internal static string Diagnostic(string runId)
        {
            var record = Read(runId); // Strict presence/identity; no setting, job or SessionState mutation.
            return Newtonsoft.Json.JsonConvert.SerializeObject(new { runId, record.ownerToken, processId = Pid,
                observedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                recordJson = SessionState.GetString(Key(runId), ""), currentKeyExists = EditorPrefs.HasKey(Preference),
                currentValue = EditorPrefs.HasKey(Preference) ? Value : 0, currentMatchesBaseline = BaselineMatches(record) });
        }
    }

    [FlowStep("acceptance.runtime_input_reload_policy_prepare", Subtitle = "准备输入重载策略", Description = "为本次运行显式设置策略例外：记录原值并临时选择 RecompileAndContinuePlaying。")]
    public sealed class PendingInputReloadPolicyPrepareStep : AcceptanceCommittedStepBase, IFlowStepMetadataProvider
    {
        protected override string ReadArgument(string json) => json;
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments)
        { try { TemporaryCompilationPolicy.ValidateOptIn(arguments); return ValidationOk(); }
            catch (Exception ex) { return ValidationError("ACCEPTANCE_POLICY_ARGUMENT_INVALID", ex.Message); } }
        internal static FlowStepMetadata Metadata(string[] modes) => new FlowStepMetadata {
            allowedModes = modes, requirements = new[] { "freshEditorState", "writeAccess" },
            recoverySupport = "unsupported", argumentSchema = "{\"type\":\"object\",\"properties\":{\"temporaryCompilationPolicyOptIn\":{\"type\":\"boolean\",\"enum\":[true]}},\"required\":[\"temporaryCompilationPolicyOptIn\"],\"additionalProperties\":false}" };
        public override FlowStepMetadata DescribeMetadata() => Metadata(new[] { "edit" });
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            TemporaryCompilationPolicy.ValidateOptIn(arguments);
            TemporaryCompilationPolicy.Prepare(runId, instanceId, (value, stage) => {
                string json = JsonUtility.ToJson(value);
                SaveCheckpoint(runId, instanceId, json);
                SaveSharedValue(runId, instanceId, "upilotAcceptanceTemporaryReloadPolicy", json);
                WriteJsonArtifact(runId, instanceId, "temporary-compilation-policy-" + stage, "temporary-compilation-policy-" + stage + ".json", json);
            });
            Succeed();
        }
    }

    [FlowStep("acceptance.runtime_input_reload_policy_restore", Subtitle = "恢复输入重载策略", Description = "作为首个 Finally 操作，在业务验证前恢复本次运行临时修改的编译偏好。")]
    public sealed class PendingInputReloadPolicyRestoreStep : AcceptanceCommittedStepBase, IFlowStepMetadataProvider
    {
        protected override string ReadArgument(string json) => json;
        public override FlowStepMetadata DescribeMetadata() => PendingInputReloadPolicyPrepareStep.Metadata(new[] { "edit", "play" });
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments)
        { try { TemporaryCompilationPolicy.ValidateOptIn(arguments); return ValidationOk(); }
            catch (Exception ex) { return ValidationError("ACCEPTANCE_POLICY_ARGUMENT_INVALID", ex.Message); } }
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            TemporaryCompilationPolicy.ValidateOptIn(arguments);
            var owned = TemporaryCompilationPolicy.Read(runId);
            TemporaryCompilationPolicy.Restore(runId, owned.ownerToken, "Finally", (value, stage) => {
                string json = JsonUtility.ToJson(value);
                SaveCheckpoint(runId, instanceId, json);
                SaveSharedValue(runId, instanceId, "upilotAcceptanceTemporaryReloadPolicy", json);
                WriteJsonArtifact(runId, instanceId, "temporary-compilation-policy-" + stage, "temporary-compilation-policy-" + stage + ".json", json);
            });
            Succeed();
        }
    }

}
#endif
