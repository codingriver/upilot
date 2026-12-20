#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot.Acceptance
{
    /// <summary>Pure plan builders and run-owned fixture business Steps; the package executor owns all sequencing.</summary>
    public static class UPilotCapabilityAcceptance
    {
        internal const string ScenePath = "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/Scenes/upilot-acceptance.unity";
        internal const string Prefix = "UPilotCapabilityFixture-";
        internal static readonly string DomainToken = Guid.NewGuid().ToString("N");
        internal static string Quote(string text) => FlowValue.String(text).valueJson;
        internal static FlowStepItem Item(string id, string step, string arguments = "", string phase = "Normal", double timeout = 20) => new()
        { instanceId = id, stepId = step, arguments = FlowAcceptancePlans.Arguments(step, arguments), phase = phase, timeoutSeconds = timeout, cleanupTimeoutSeconds = 10, pollIntervalSeconds = .1 };

        public static string BuildPlanJson()
        {
            string token = Guid.NewGuid().ToString("N");
            string target = "{\"scenePath\":" + Quote(ScenePath) + ",\"hierarchy\":[" + Quote(Prefix + token) + "]}";
            string component = "\"target\":" + target + ",\"componentType\":\"UnityEngine.BoxCollider\",\"propertyPath\":\"m_IsTrigger\",\"valueType\":\"boolean\"";
            var items = new List<FlowStepItem>
            {
                Item("capture", "upilot.console_capture_start"),
                Item("scene", "upilot.open_scene", ScenePath, timeout:120),
                Item("play", "upilot.enter_play_mode", timeout:180),
                Item("prepare", "acceptance.capability_prepare", token),
                Item("object", "upilot.object_wait", "{\"target\":" + target + "}"),
                Item("deactivate", "upilot.object_set_active", "{\"target\":" + target + ",\"value\":false,\"restoreKey\":\"acceptance.active\"}"),
                Item("inactive", "upilot.object_assert", "{\"target\":" + target + ",\"condition\":\"activeSelf\",\"expected\":false}"),
                Item("set", "upilot.component_set", "{" + component + ",\"value\":true,\"restoreKey\":\"acceptance.trigger\"}"),
                Item("assert", "upilot.component_assert", "{" + component + ",\"condition\":\"property\",\"expected\":true}"),
                Item("business", "acceptance.capability_readback", token),
                Item("restore-component", "upilot.component_set", "{\"action\":\"restore\",\"restoreKey\":\"acceptance.trigger\"}", "Finally"),
                Item("verify-component", "upilot.component_assert", "{" + component + ",\"condition\":\"property\",\"expected\":false}", "Finally"),
                Item("restore-active", "upilot.object_set_active", "{\"action\":\"restore\",\"restoreKey\":\"acceptance.active\"}", "Finally"),
                Item("cleanup", "acceptance.capability_cleanup", token, "Finally"),
                Item("edit", "upilot.enter_edit_mode", phase:"Finally", timeout:180),
            };
            return FlowAcceptancePlans.Build(new FlowStepPlan { steps = items.ToArray() });
        }

        public static string BuildReloadPlanJson() => FlowAcceptancePlans.Build(new FlowStepPlan { steps = new[]
        {
            Item("capture", "upilot.console_capture_start"), Item("scene", "upilot.open_scene", ScenePath, timeout:120),
            Item("before", "acceptance.capability_reload_before"), Item("play", "upilot.enter_play_mode", timeout:180),
            Item("verify-reload", "acceptance.capability_reload_after"), Item("edit", "upilot.enter_edit_mode", phase:"Finally", timeout:180),
        } });

        internal static void ValidateToken(string token)
        { if (token == null || token.Length != 32 || token.Any(c => !Uri.IsHexDigit(c))) throw new FormatException("Expected a fixture token."); }
        internal static UPilotCapabilityFixtureOwner Find(string runId, string token, bool allowMissing = false)
        {
            var matches = Resources.FindObjectsOfTypeAll<UPilotCapabilityFixtureOwner>()
                .Where(o => o != null && o.ownerRunId == runId && o.token == token && o.gameObject.scene.path == ScenePath).ToArray();
            if (matches.Length > 1) throw new InvalidOperationException("Fixture ownership is ambiguous.");
            if (matches.Length == 0 && !allowMissing) throw new InvalidOperationException("The run-owned fixture is missing.");
            return matches.SingleOrDefault();
        }
    }

    public abstract class CapabilityFixtureStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments)
        { try { UPilotCapabilityAcceptance.ValidateToken(arguments); return ValidationOk(); } catch (FormatException ex) { return ValidationError("FIXTURE_ARGUMENT_INVALID", ex.Message); } }
    }
    [FlowStep("acceptance.capability_prepare", Description = "在显式 PlayMode 和已加载的验收场景中创建本次运行拥有的对象与 BoxCollider，保存创建意图和归属标识。", Subtitle = "准备能力契约验收")]
    public sealed class CapabilityPrepareStep : CapabilityFixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!EditorApplication.isPlaying) throw new InvalidOperationException("Fixture creation requires explicit PlayMode.");
            var scene = SceneManager.GetSceneByPath(UPilotCapabilityAcceptance.ScenePath);
            if (!scene.IsValid() || !scene.isLoaded || UPilotCapabilityAcceptance.Find(runId, arguments, true) != null)
                throw new InvalidOperationException("Fixture scene or ownership is invalid.");
            SaveCheckpoint(runId, instanceId, "{\"intent\":true,\"token\":" + UPilotCapabilityAcceptance.Quote(arguments) + "}");
            var target = new GameObject(UPilotCapabilityAcceptance.Prefix + arguments);
            SceneManager.MoveGameObjectToScene(target, scene);
            var owner = target.AddComponent<UPilotCapabilityFixtureOwner>(); owner.ownerRunId = runId; owner.token = arguments;
            target.AddComponent<BoxCollider>().isTrigger = false;
            Succeed();
        }
    }
    [FlowStep("acceptance.capability_readback", Description = "回读自有夹具的实际 activeSelf 与 BoxCollider.isTrigger，验证对象未激活且碰撞体为触发器，并保存证据。", Subtitle = "回读能力操作结果")]
    public sealed class CapabilityReadbackStep : CapabilityFixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            var owner = UPilotCapabilityAcceptance.Find(runId, arguments);
            if (owner.gameObject.activeSelf || !owner.GetComponent<BoxCollider>().isTrigger)
                throw new InvalidOperationException("Actual Unity state does not match the requested inactive trigger fixture.");
            WriteJsonArtifact(runId, instanceId, "capability-readback", "readback.json", "{\"activeSelf\":false,\"isTrigger\":true,\"verified\":true}");
            Succeed();
        }
    }
    [FlowStep("acceptance.capability_cleanup", Description = "验证自有夹具的原始激活与组件状态已恢复，销毁该夹具并验证释放，保存恢复结果。", Subtitle = "清理能力契约验收")]
    public sealed class CapabilityCleanupStep : CapabilityFixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            var owner = UPilotCapabilityAcceptance.Find(runId, arguments, true);
            bool baselineVerified = owner != null;
            if (owner != null)
            {
                if (!owner.gameObject.activeSelf || owner.GetComponent<BoxCollider>().isTrigger)
                    throw new InvalidOperationException("Original component and active values were not restored.");
                UnityEngine.Object.DestroyImmediate(owner.gameObject);
            }
            if (UPilotCapabilityAcceptance.Find(runId, arguments, true) != null) throw new InvalidOperationException("Fixture release was not verified.");
            WriteJsonArtifact(runId, instanceId, "capability-restoration", "restoration.json",
                "{\"baselineVerified\":" + (baselineVerified ? "true" : "false") + ",\"ownedFixtureReleased\":true}");
            Succeed();
        }
    }
    [Serializable] internal sealed class CapabilityReloadEvidence { public string runId, beforeDomain, afterDomain; public int processId; }
    [Serializable] internal sealed class CapabilityReloadShared { public CapabilityReloadEvidence upilotAcceptanceReload; }
    [Serializable] internal sealed class CapabilityReloadContext { public CapabilityReloadShared shared; }
    [FlowStep("acceptance.capability_reload_before", Description = "在共享状态中记录当前运行、Unity 进程和托管域身份，作为后续重载验证的基线。", Subtitle = "准备能力重载验证")]
    public sealed class CapabilityReloadBeforeStep : AcceptanceCommittedStepBase
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            var evidence = new CapabilityReloadEvidence { runId = runId, beforeDomain = UPilotCapabilityAcceptance.DomainToken,
                processId = System.Diagnostics.Process.GetCurrentProcess().Id };
            SaveSharedValue(runId, instanceId, "upilotAcceptanceReload", JsonUtility.ToJson(evidence)); Succeed();
        }
    }
    [FlowStep("acceptance.capability_reload_after", Description = "验证同一运行和 Unity 进程中确实发生托管域变更且仍处于 PlayMode，随后保存重载证据；不修改设置来强制重载。", Subtitle = "验证能力重载恢复结果")]
    public sealed class CapabilityReloadAfterStep : AcceptanceCommittedStepBase
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            var evidence = JsonUtility.FromJson<CapabilityReloadContext>(contextJson)?.shared?.upilotAcceptanceReload;
            if (evidence == null || evidence.runId != runId || evidence.processId != System.Diagnostics.Process.GetCurrentProcess().Id
                || evidence.beforeDomain == UPilotCapabilityAcceptance.DomainToken || !EditorApplication.isPlaying)
                throw new InvalidOperationException("A real managed-domain change in the original Unity process was not observed; no settings were changed to force it.");
            evidence.afterDomain = UPilotCapabilityAcceptance.DomainToken;
            WriteJsonArtifact(runId, instanceId, "domain-reload", "domain-reload.json", JsonUtility.ToJson(evidence)); Succeed();
        }
    }
}
#endif
