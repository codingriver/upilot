#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Acceptance
{
    [FlowStep("acceptance.runtime_ui_arm_focus_loss", Subtitle = "准备运行时焦点丢失验证", Description = "安排夹具在真实文本事件之后执行一次自有的焦点变更，本步骤不派发输入。")]
    public sealed class RuntimeUiArmFocusLossStep : AcceptanceCommittedStepBase
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            var owners = UPilotRuntimeUiAutomationAcceptance.Owned(runId);
            if (owners.Length != 1 || owners[0].Backend != arguments || owners[0].FocusLosses != 0)
                throw new InvalidOperationException("ACCEPTANCE_FOCUS_INTERFERENCE_OWNER_MISMATCH");
            owners[0].InterruptNextInput = true; Succeed();
        }
    }
    [FlowStep("acceptance.runtime_ui_assert_focus_loss", Subtitle = "验证运行时焦点丢失结果", Description = "验证确实发生了一次焦点丢失，并且原始夹具接收到了最终输入值。")]
    public sealed class RuntimeUiAssertFocusLossStep : AcceptanceCommittedStepBase
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            var owners = UPilotRuntimeUiAutomationAcceptance.Owned(runId);
            if (owners.Length != 1 || owners[0].Backend != arguments || owners[0].FocusLosses != 1 || owners[0].InterruptNextInput)
                throw new InvalidOperationException("ACCEPTANCE_FOCUS_INTERFERENCE_NOT_OBSERVED");
            Succeed();
        }
    }
    public static class UPilotRuntimeUiAutomationAcceptance
    {
        public const string Expected = "runtime-saved";
        /// <summary>Only builds a plan. Submit through official Operation validation/start.</summary>
        public static string BuildPlanJson(string backend) => Build(backend, false, SceneManager.GetActiveScene().path);
        public static string BuildPlanJson(string backend, string scene) => Build(backend, false, scene);
        public static string BuildNoEffectPlanJson(string backend) => Build(backend, true, SceneManager.GetActiveScene().path);
        public const string AcceptanceScene =
            "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/upilot-acceptance.unity";

        private static string Build(string backend, bool noEffect, string scene, bool recoverFocus = false, bool onScreen = false)
        {
            ValidateBackend(backend);
            if (string.IsNullOrEmpty(scene) || !(scene.StartsWith("Assets/", StringComparison.Ordinal) || scene.StartsWith("Packages/io.github.codingriver.upilot.tests/", StringComparison.Ordinal)))
                throw new InvalidOperationException("Select a saved, authorized Assets scene before composing runtime acceptance.");
            string Args(string control, string condition = null, string expected = null, string text = null, string mode = null)
            {
                var target = new FlowObjectSelector { scenePath = scene,
                    hierarchy = backend == "uitoolkit" ? new[] { UPilotRuntimeUiFixtureOwner.RootName }
                        : new[] { UPilotRuntimeUiFixtureOwner.RootName, control } };
                var data = new UiArguments { backend = backend, target = target,
                    elementName = backend == "uitoolkit" ? control : null,
                    condition = condition, expected = expected, text = text, mode = mode };
                // Exclude inapplicable fields; each Step uses its strict grammar.
                var fields = new List<string> { "\"backend\":" + Quote(data.backend), "\"target\":" + TargetJson(target) };
                if (data.elementName != null) fields.Add("\"elementName\":" + Quote(data.elementName));
                if (condition != null) fields.Add("\"condition\":" + Quote(condition));
                if (expected != null) fields.Add("\"expected\":" + Quote(expected));
                if (text != null) fields.Add("\"text\":" + Quote(text));
                if (mode != null) fields.Add("\"mode\":" + Quote(mode));
                return "{" + string.Join(",", fields) + "}";
            }
            var items = new List<FlowStepItem>
            {
                Item("play", "upilot.enter_play_mode", "", timeout:180),
                Item("prepare", "acceptance.runtime_ui_prepare", onScreen ? "uitoolkit-screen" : backend),
                Item("ready", "upilot.runtime_ui_wait", (string)Args("input", "interactable")),
                Item("replace", "upilot.runtime_ui_input", (string)Args("input", text:"runtime", mode:"replace")),
                Item("append", "upilot.runtime_ui_input", (string)Args("input", text:"-saved", mode:"append")),
                Item("input-value", "upilot.runtime_ui_assert", (string)Args("input", "value", Expected)),
                Item("click", "upilot.runtime_ui_click", (string)Args(noEffect ? "no-effect" : "save")),
                Item("saved", noEffect ? "upilot.runtime_ui_assert" : "upilot.runtime_ui_wait", (string)Args("saved", "text", Expected)),
                Item("business", "acceptance.runtime_ui_assert_saved", backend),
                Item("restore", "acceptance.runtime_ui_cleanup", backend, "Finally"),
                Item("edit", "upilot.enter_edit_mode", "", "Finally",180),
            };
            if (recoverFocus)
            {
                items.Insert(0, Item("scene", "upilot.open_scene", scene));
                items.Insert(items.FindIndex(item => item.instanceId == "replace"),
                    Item("arm-focus-loss", "acceptance.runtime_ui_arm_focus_loss", backend));
                items.Insert(items.FindIndex(item => item.instanceId == "click"),
                    Item("focus-loss-observed", "acceptance.runtime_ui_assert_focus_loss", backend));
            }
            return FlowAcceptancePlans.Build(new FlowStepPlan { steps = items.ToArray() });
        }
        private static string TargetJson(FlowObjectSelector target)
        {
            return "{\"scenePath\":" + Quote(target.scenePath) + ",\"hierarchy\":[" + string.Join(",", target.hierarchy.Select(Quote)) + "]}";
        }
        private static string Quote(string value) => JsonConvert.ToString(value);

        private sealed class UiArguments { public string backend, elementName, condition, expected, text, mode; public FlowObjectSelector target; }
        private static FlowStepItem Item(string id, string step, string arguments, string phase = "Normal", double timeout = 20) =>
            new FlowStepItem { instanceId = id, stepId = step, arguments = FlowAcceptancePlans.Arguments(step, arguments), phase = phase,
                timeoutSeconds = timeout, cleanupTimeoutSeconds = 10, pollIntervalSeconds = .1 };
        internal static void ValidateBackend(string backend)
        { if (backend != "uitoolkit" && backend != "ugui" && backend != "tmp" && backend != "gestures" && backend != "gestures-toolkit" && backend != "gestures-reload") throw new ArgumentException("Expected uitoolkit, ugui, gestures or tmp."); }
        internal static UPilotRuntimeUiFixtureOwner[] Owned(string runId) => Resources.FindObjectsOfTypeAll<UPilotRuntimeUiFixtureOwner>()
            .Where(owner => owner != null && owner.OwnerRunId == runId).ToArray();

        internal const string EnvironmentKey = "upilotAcceptanceRuntimeEnvironment";
        internal static RuntimeUiEnvironmentEvidence Environment(string contextJson)
        {
            const string invalid = "ACCEPTANCE_RUNTIME_UI_ENVIRONMENT_RECORD_INVALID";
            JObject context;
            try
            {
                context = JObject.Parse(contextJson, new JsonLoadSettings
                    { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            }
            catch (JsonException ex) { throw new FormatException(invalid, ex); }
            if (!context.TryGetValue("shared", StringComparison.Ordinal, out var sharedToken)) return null;
            if (!(sharedToken is JObject shared)) throw new FormatException(invalid);
            if (!shared.TryGetValue(EnvironmentKey, StringComparison.Ordinal, out var token)) return null;
            if (!(token is JObject record)) throw new FormatException(invalid);
            // JsonUtility materializes absent nested classes and defaults absent primitive
            // fields. Establish actual JSON presence and types before converting any DTO.
            void Require(string name, JTokenType type)
            {
                if (!record.TryGetValue(name, StringComparison.Ordinal, out var value) || value.Type != type)
                    throw new FormatException(invalid + ": " + name);
            }
            Require("version", JTokenType.Integer);
            foreach (var name in new[] { "ownerRunId", "ownerInstanceId", "backend" }) Require(name, JTokenType.String);
            foreach (var name in new[] { "baselineCaptured", "baseline", "writeIntent", "enabledVerified",
                "resourcesReleased", "restored", "actual" }) Require(name, JTokenType.Boolean);
            Require("preparedFrame", JTokenType.Integer);
            Require("restoredFrame", JTokenType.Integer);
            return JsonUtility.FromJson<RuntimeUiEnvironmentEvidence>(record.ToString(Formatting.None));
        }
        internal static void RequireEnvironmentOwner(RuntimeUiEnvironmentEvidence evidence, string runId, string backend)
        {
            if (evidence == null || evidence.version != 1 || !evidence.baselineCaptured
                || evidence.ownerRunId != runId || string.IsNullOrEmpty(evidence.ownerInstanceId)
                || evidence.backend != backend || evidence.writeIntent != !evidence.baseline)
                throw new InvalidOperationException("ACCEPTANCE_RUNTIME_UI_ENVIRONMENT_IDENTITY_INVALID");
        }
    }

    [Serializable] internal sealed class RuntimeUiEnvironmentEvidence
    {
        public int version = 1;
        public string ownerRunId, ownerInstanceId, backend;
        public bool baselineCaptured, baseline, writeIntent, enabledVerified, resourcesReleased, restored, actual;
        public int preparedFrame, restoredFrame;
    }

    [FlowStep("acceptance.runtime_ui_prepare", Subtitle = "准备运行时界面验收", Description = "在稳定 PlayMode 中创建属于本次运行的真实运行时界面夹具。")]
    public sealed class RuntimeUiAcceptancePrepareStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId,string instanceId,string contextJson,string arguments) =>
            arguments == "gestures-toolkit" || arguments == "gestures-reload" || arguments == "gestures" || arguments == "uitoolkit-screen" || arguments == "uitoolkit" || arguments == "ugui" || arguments == "tmp" ? ValidationOk() : ValidationError("ACCEPTANCE_RUNTIME_UI_ARGUMENT_INVALID", "Expected a runtime UI backend.");
        protected override void Apply(string runId,string instanceId,string contextJson,string arguments)
        {
            bool onScreen = arguments == "uitoolkit-screen";
            if (onScreen) arguments = "uitoolkit";
            RuntimeUiAutomationService.RequirePlayMode(); UPilotRuntimeUiAutomationAcceptance.ValidateBackend(arguments);
            if (Resources.FindObjectsOfTypeAll<GameObject>().Any(go => go.scene.IsValid() && go.name == UPilotRuntimeUiFixtureOwner.RootName))
            { Fail("ACCEPTANCE_RUNTIME_UI_EXISTS", "Preserve the existing runtime fixture; no ownership was adopted."); return; }
            if (!UPilotRuntimeUiFixtureOwner.Factories.TryGetValue(arguments, out var create))
            { Fail("ACCEPTANCE_RUNTIME_UI_BACKEND_UNAVAILABLE", "The optional fixture backend is not installed."); return; }

            if (UPilotRuntimeUiAutomationAcceptance.Environment(contextJson) != null)
                throw new InvalidOperationException("ACCEPTANCE_RUNTIME_UI_ENVIRONMENT_ALREADY_OWNED");
            var environment = new RuntimeUiEnvironmentEvidence
            {
                ownerRunId = runId, ownerInstanceId = instanceId, backend = arguments,
                baselineCaptured = true, baseline = Application.runInBackground,
            };
            environment.writeIntent = !environment.baseline;
            environment.actual = environment.baseline;
            // Persist the original run's ownership and baseline before either a live setting
            // or a fixture is changed. Only the explicit Finally Step restores this scope.
            string baselineJson = JsonUtility.ToJson(environment);
            SaveSharedValue(runId, instanceId, UPilotRuntimeUiAutomationAcceptance.EnvironmentKey, baselineJson);
            WriteJsonArtifact(runId, instanceId, "runtime-environment-baseline", "runtime-environment-baseline.json", baselineJson);
            if (environment.writeIntent) Application.runInBackground = true;
            if (!Application.runInBackground)
                throw new InvalidOperationException("ACCEPTANCE_RUNTIME_UI_ENVIRONMENT_ENABLE_FAILED");
            environment.enabledVerified = true;
            environment.actual = Application.runInBackground;
            environment.preparedFrame = Time.frameCount;
            string preparedJson = JsonUtility.ToJson(environment);
            SaveSharedValue(runId, instanceId, UPilotRuntimeUiAutomationAcceptance.EnvironmentKey, preparedJson);
            WriteJsonArtifact(runId, instanceId, "runtime-environment-prepared", "runtime-environment-prepared.json", preparedJson);
            SaveCheckpoint(runId, instanceId, "{\"creationIntent\":true}");
            var fixture = onScreen ? UPilotRuntimeUiFixtureOwner.CreateToolkit(runId, true) : create(runId);
            if (fixture == null || fixture.OwnerRunId != runId)
            { Fail("ACCEPTANCE_RUNTIME_UI_OWNERSHIP_FAILED", "The fixture did not retain its original run owner."); return; }
            Succeed();
        }
    }

    [FlowStep("acceptance.runtime_ui_assert_saved", Subtitle = "验证运行时界面保存结果", Description = "检查真实运行时界面的业务数据，并验证保存按钮恰好被点击一次。")]
    public sealed class RuntimeUiAcceptanceAssertSavedStep : AcceptanceCommittedStepBase
    {
        protected override void Apply(string runId,string instanceId,string contextJson,string arguments)
        {
            var owned = UPilotRuntimeUiAutomationAcceptance.Owned(runId);
            if (owned.Length != 1 || owned[0].Backend != arguments || owned[0].Saved != UPilotRuntimeUiAutomationAcceptance.Expected
                || owned[0].SaveClicks != 1 || owned[0].NoEffectClicks != 0)
            { Fail("ACCEPTANCE_RUNTIME_UI_SAVE_MISMATCH", "Actual saved value or click count did not match."); return; }
            Succeed();
        }
    }

    [FlowStep("acceptance.runtime_ui_cleanup", Subtitle = "清理运行时界面验收", Description = "仅销毁当前运行拥有的运行时界面，并验证其资源已消失。")]
    public sealed class RuntimeUiAcceptanceCleanupStep : AcceptanceCommittedStepBase
    {
        private UnityEngine.Object[] _owned;
        private RuntimeUiEnvironmentEvidence _environment;
        protected override void Apply(string runId,string instanceId,string contextJson,string arguments)
        {
            var fixtures = UPilotRuntimeUiAutomationAcceptance.Owned(runId);
            _environment = UPilotRuntimeUiAutomationAcceptance.Environment(contextJson);
            if (_environment == null)
            {
                if (fixtures.Length != 0)
                    throw new InvalidOperationException("ACCEPTANCE_RUNTIME_UI_ENVIRONMENT_BASELINE_MISSING");
                // A skipped/rejected Prepare has not acquired or changed this environment.
                WriteJsonArtifact(runId, instanceId, "runtime-environment-restoration", "runtime-environment-restoration.json",
                    "{\"prepareDispatched\":false,\"restorationRequired\":false,\"ownedResourcesReleased\":true}");
                Succeed(); return;
            }
            UPilotRuntimeUiAutomationAcceptance.RequireEnvironmentOwner(_environment, runId, arguments);
            if (_environment.restored || fixtures.Any(owner => owner.Backend != arguments)
                || _environment.enabledVerified && !Application.runInBackground)
                throw new InvalidOperationException("ACCEPTANCE_RUNTIME_UI_ENVIRONMENT_CONFLICT");
            if (fixtures.Length == 1 && arguments.StartsWith("gestures", StringComparison.Ordinal))
            {
                WriteJsonArtifact(runId, instanceId, "gesture-receivers", "gesture-receivers.json",
                    JsonUtility.ToJson(fixtures[0].gestures));
            }
            _owned = fixtures.SelectMany(owner => owner.OwnedResources.Concat(new UnityEngine.Object[] { owner.gameObject })).ToArray();
            foreach (var owner in fixtures) UnityEngine.Object.Destroy(owner.gameObject);
            CompleteIfReleased(runId, instanceId);
        }
        protected override bool ObservationReady(string runId, string instanceId, string contextJson, string arguments) =>
            _owned != null && _owned.All(resource => resource == null) && UPilotRuntimeUiAutomationAcceptance.Owned(runId).Length == 0;
        protected override void ApplyObservation(string runId,string instanceId,string contextJson,string arguments)
        {
            if (IsRunning)
            {
                var current = UPilotRuntimeUiAutomationAcceptance.Environment(contextJson);
                UPilotRuntimeUiAutomationAcceptance.RequireEnvironmentOwner(current, runId, arguments);
                if (_environment == null || current.ownerInstanceId != _environment.ownerInstanceId
                    || current.baseline != _environment.baseline || current.enabledVerified != _environment.enabledVerified
                    || current.restored || current.resourcesReleased)
                    throw new InvalidOperationException("ACCEPTANCE_RUNTIME_UI_ENVIRONMENT_CONFLICT");
                _environment = current;
                CompleteIfReleased(runId, instanceId);
            }
        }

        private void CompleteIfReleased(string runId, string instanceId)
        {
            if (_owned == null || _owned.Any(resource => resource != null)
                || UPilotRuntimeUiAutomationAcceptance.Owned(runId).Length != 0) return;
            if (_environment.enabledVerified && !Application.runInBackground)
                throw new InvalidOperationException("ACCEPTANCE_RUNTIME_UI_ENVIRONMENT_CONFLICT");
            // Destroy and the fixture's OnDestroy may each defer resource release to later
            // player frames. Keep background execution enabled until all are really gone.
            _environment.resourcesReleased = true;
            SaveSharedValue(runId, instanceId, UPilotRuntimeUiAutomationAcceptance.EnvironmentKey, JsonUtility.ToJson(_environment));
            if (Application.runInBackground != _environment.baseline)
                Application.runInBackground = _environment.baseline;
            _environment.actual = Application.runInBackground;
            if (_environment.actual != _environment.baseline)
                throw new InvalidOperationException("ACCEPTANCE_RUNTIME_UI_ENVIRONMENT_RESTORE_FAILED");
            _environment.restored = true;
            _environment.restoredFrame = Time.frameCount;
            string restoredJson = JsonUtility.ToJson(_environment);
            SaveSharedValue(runId, instanceId, UPilotRuntimeUiAutomationAcceptance.EnvironmentKey, restoredJson);
            WriteJsonArtifact(runId, instanceId, "runtime-environment-restoration", "runtime-environment-restoration.json", restoredJson);
            Succeed();
        }
    }
}
#endif
