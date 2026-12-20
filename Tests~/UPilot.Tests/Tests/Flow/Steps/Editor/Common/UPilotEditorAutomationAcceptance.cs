#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.Linq;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Acceptance
{
    /// <summary>Owned temporary Editor UI fixtures. Plans are submitted to the ordinary UPilot executor.</summary>
    public static class UPilotEditorAutomationAcceptance
    {
        public const string ToolkitMenu = "UPilot/开发工具/验收/Editor Automation/UI Toolkit";
        public const string ImguiMenu = "UPilot/开发工具/验收/Editor Automation/IMGUI";
        public const string ToolkitTitle = "UPilot Editor Steps UITK";
        public const string ImguiTitle = "UPilot Editor Steps IMGUI";
        public const string Expected = "draft-saved";
        public static int MenuInvocations { get; private set; }

        [MenuItem(ToolkitMenu)]
        private static void OpenToolkit() => Open<UPilotEditorAutomationToolkitWindow>(ToolkitTitle, UPilotEditorAutomationToolkitWindow.DisplayTitle);

        [MenuItem(ImguiMenu)]
        private static void OpenImgui() => Open<UPilotEditorAutomationImguiWindow>(ImguiTitle, UPilotEditorAutomationImguiWindow.DisplayTitle);

        private static void Open<T>(string runTitle, string displayTitle) where T : UPilotEditorAutomationWindow
        {
            string creationKey = CreationKey(typeof(T));
            string ownerRunId = SessionState.GetString(creationKey, "");
            string title = string.IsNullOrEmpty(ownerRunId) ? displayTitle : runTitle;
            var existing = Resources.FindObjectsOfTypeAll<T>()
                .Where(window => window.titleContent.text == title).ToArray();
            if (existing.Length != 0)
            {
                if (string.IsNullOrEmpty(ownerRunId) && existing.Length == 1)
                {
                    existing[0].Focus();
                    return;
                }
                throw new InvalidOperationException("An Editor automation fixture is already open; preserve its original ownership.");
            }

            SessionState.EraseString(creationKey);
            var window = ScriptableObject.CreateInstance<T>();
            window.OwnerRunId = ownerRunId;
            window.Owned = !string.IsNullOrEmpty(ownerRunId);
            window.SetFixtureTitle(title);
            if (window is UPilotEditorAutomationImguiWindow imgui)
            {
                imgui.ShowSavePage();
                FlowFixtureWindowPlacement.ShowUtility(imgui, UPilotEditorAutomationImguiWindow.OpeningSize);
            }
            else
            {
                FlowFixtureWindowPlacement.ShowUtility(window, UPilotEditorAutomationToolkitWindow.OpeningSize);
            }
            window.Repaint();
            MenuInvocations++;
        }

        /// <summary>Returns a complete plan; this helper performs no UI actions and starts no run.</summary>
        public static string BuildPlanJson(bool imgui) => Build(imgui, false, false);
        public static string BuildNoEffectPlanJson(bool imgui) => Build(imgui, true, false);
        public static string BuildCancelPlanJson(bool imgui) => Build(imgui, false, true);

        private static string Build(bool imgui, bool noEffect, bool awaitCancellation)
        {
            var type = imgui ? typeof(UPilotEditorAutomationImguiWindow) : typeof(UPilotEditorAutomationToolkitWindow);
            string title = imgui ? ImguiTitle : ToolkitTitle;
            var items = new List<FlowStepItem>
            {
                Item("prepare", "acceptance.editor_automation_prepare", imgui ? "imgui" : "uitoolkit"),
                Item("open", "upilot.editor_menu_execute", JsonUtility.ToJson(new MenuArguments { menuPath = imgui ? ImguiMenu : ToolkitMenu })),
                Item("window", "upilot.editor_wait", JsonUtility.ToJson(new ConditionArguments
                    { windowType = type.FullName, windowTitle = title, condition = "windowExists" })),
                Item("ready", "upilot.editor_wait", JsonUtility.ToJson(new ConditionArguments
                    { windowType = type.FullName, windowTitle = title, elementName = "input", condition = "interactable" })),
            };
            if (awaitCancellation)
                items.Add(Item("pending", "upilot.editor_wait", JsonUtility.ToJson(new ConditionArguments
                    { windowType = type.FullName, windowTitle = title, elementName = "never-created", condition = "exists" })));
            else
            {
                items.Add(Item("replace", "upilot.editor_input", JsonUtility.ToJson(new InputArguments
                    { windowType = type.FullName, windowTitle = title, elementName = "input", text = "draft", mode = "replace" })));
                items.Add(Item("append", "upilot.editor_input", JsonUtility.ToJson(new InputArguments
                    { windowType = type.FullName, windowTitle = title, elementName = "input", text = "-saved", mode = "append" })));
                items.Add(Item("input-value", "upilot.editor_assert", JsonUtility.ToJson(new ValueArguments
                    { windowType = type.FullName, windowTitle = title, elementName = "input", condition = "value", expected = Expected })));
                items.Add(Item("save", "upilot.editor_click", JsonUtility.ToJson(new TargetArguments
                    { windowType = type.FullName, windowTitle = title, elementName = noEffect ? "no-effect" : "save" })));
                items.Add(Item("saved", noEffect ? "upilot.editor_assert" : "upilot.editor_wait", JsonUtility.ToJson(new ValueArguments
                    { windowType = type.FullName, windowTitle = title, elementName = "saved", condition = "text", expected = Expected })));
                items.Add(Item("business", "acceptance.editor_automation_assert_saved", imgui ? "imgui" : "uitoolkit"));
            }
            items.Add(Item("restore", "acceptance.editor_automation_cleanup", imgui ? "imgui" : "uitoolkit", "Finally"));
            return FlowAcceptancePlans.Build(new FlowStepPlan { steps = items.ToArray() });
        }

        private static FlowStepItem Item(string instanceId, string stepId, string arguments, string phase = "Normal") =>
            new FlowStepItem { instanceId = instanceId, stepId = stepId, arguments = FlowAcceptancePlans.Arguments(stepId, arguments), phase = phase,
                timeoutSeconds = 20, cleanupTimeoutSeconds = 5, pollIntervalSeconds = .1 };

        internal static Type WindowType(string argument) => argument == "imgui"
            ? typeof(UPilotEditorAutomationImguiWindow) : typeof(UPilotEditorAutomationToolkitWindow);

        private static string CreationKey(Type type) => "CodingRiver.UPilot.Acceptance.EditorAutomation.PendingOwner." + type.FullName;

        internal static string PrepareCreation(string runId, string argument)
        {
            var type = WindowType(argument);
            string title = argument == "imgui" ? ImguiTitle : ToolkitTitle;
            if (Resources.FindObjectsOfTypeAll<UPilotEditorAutomationWindow>()
                .Any(window => window.GetType() == type && window.titleContent.text == title))
                return "ACCEPTANCE_EDITOR_FIXTURE_EXISTS";
            string key = CreationKey(type);
            string pendingOwner = SessionState.GetString(key, "");
            if (!string.IsNullOrEmpty(pendingOwner) && pendingOwner != runId)
                return "ACCEPTANCE_EDITOR_CREATION_BUSY";
            SessionState.SetString(key, runId);
            return "";
        }

        internal static void ClearCreation(string runId, string argument)
        {
            string key = CreationKey(WindowType(argument));
            if (!string.IsNullOrEmpty(runId) && SessionState.GetString(key, "") == runId)
                SessionState.EraseString(key);
        }

        internal static UPilotEditorAutomationWindow[] OwnedWindows(string argument, string runId)
        {
            if (string.IsNullOrEmpty(runId)) return Array.Empty<UPilotEditorAutomationWindow>();
            Type type = WindowType(argument);
            return Resources.FindObjectsOfTypeAll<UPilotEditorAutomationWindow>()
                .Where(w => w.Owned && w.OwnerRunId == runId && w.GetType() == type).ToArray();
        }

        /// <summary>Emergency fixture cleanup only; production-plan cleanup uses its Finally item.</summary>
        public static string CleanupOwnedFixtures(string runId)
        {
            if (string.IsNullOrEmpty(runId)) return JsonUtility.ToJson(new CleanupResult { ok = false });
            foreach (var argument in new[] { "imgui", "uitoolkit" })
            {
                foreach (var window in OwnedWindows(argument, runId)) window.Close();
                ClearCreation(runId, argument);
            }
            return JsonUtility.ToJson(new CleanupResult { ok = OwnedWindows("imgui", runId).Length == 0
                && OwnedWindows("uitoolkit", runId).Length == 0 });
        }

        [Serializable] private sealed class CleanupResult { public bool ok; }
        [Serializable] private sealed class MenuArguments { public string menuPath; }
        [Serializable] private class TargetArguments { public string windowType, windowTitle, elementName; }
        [Serializable] private sealed class InputArguments : TargetArguments { public string text, mode; }
        [Serializable] private sealed class ConditionArguments : TargetArguments { public string condition; }
        [Serializable] private sealed class ValueArguments : TargetArguments { public string condition, expected; }
    }

    [FlowStep("acceptance.editor_automation_prepare", Subtitle = "准备编辑器界面验收", Description = "拒绝复用已存在的夹具，并为本次运行准备一次自有菜单创建操作。")]
    public sealed class EditorAutomationPrepareStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments) =>
            arguments == "imgui" || arguments == "uitoolkit" ? ValidationOk() : ValidationError("ACCEPTANCE_EDITOR_ARGUMENT_INVALID", "Expected imgui or uitoolkit.");

        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            if (string.IsNullOrEmpty(runId) || arguments != "imgui" && arguments != "uitoolkit")
            { Fail("ACCEPTANCE_EDITOR_ARGUMENT_INVALID", "Expected an original run identity and imgui or uitoolkit."); return; }
            string error = UPilotEditorAutomationAcceptance.PrepareCreation(runId, arguments);
            if (!string.IsNullOrEmpty(error))
            { Fail(error, "An existing fixture or creation context belongs to another invocation; nothing was adopted."); return; }
            Succeed();
        }
    }

    [FlowStep("acceptance.editor_automation_assert_saved", Subtitle = "验证编辑器界面保存结果", Description = "验证本次运行的编辑器夹具实际保存值，以及精确的点击次数。")]
    public sealed class EditorAutomationAssertSavedStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments) =>
            arguments == "imgui" || arguments == "uitoolkit" ? ValidationOk() : ValidationError("ACCEPTANCE_EDITOR_ARGUMENT_INVALID", "Expected imgui or uitoolkit.");

        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            if (arguments != "imgui" && arguments != "uitoolkit")
            { Fail("ACCEPTANCE_EDITOR_ARGUMENT_INVALID", "Expected imgui or uitoolkit."); return; }
            var windows = UPilotEditorAutomationAcceptance.OwnedWindows(arguments, runId);
            if (windows.Length != 1 || windows[0].Saved != UPilotEditorAutomationAcceptance.Expected
                || windows[0].Draft != UPilotEditorAutomationAcceptance.Expected || windows[0].SaveClicks != 1 || windows[0].NoEffectClicks != 0)
            { Fail("ACCEPTANCE_EDITOR_SAVE_MISMATCH", "Expected one save click and the actual draft and saved values to match."); return; }
            Succeed();
        }
    }

    [FlowStep("acceptance.editor_automation_cleanup", Subtitle = "清理编辑器界面验收", Description = "仅关闭本次运行拥有的编辑器自动化夹具，并验证其已释放。")]
    public sealed class EditorAutomationCleanupStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments) =>
            arguments == "imgui" || arguments == "uitoolkit" ? ValidationOk() : ValidationError("ACCEPTANCE_EDITOR_ARGUMENT_INVALID", "Expected imgui or uitoolkit.");

        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            if (arguments != "imgui" && arguments != "uitoolkit")
            { Fail("ACCEPTANCE_EDITOR_ARGUMENT_INVALID", "Expected imgui or uitoolkit."); return; }
            UPilotEditorAutomationAcceptance.ClearCreation(runId, arguments);
            foreach (var window in UPilotEditorAutomationAcceptance.OwnedWindows(arguments, runId))
            {
                if (window is UPilotEditorAutomationImguiWindow imgui)
                    WriteJsonArtifact(runId, instanceId, "imgui-layout-observation", "imgui-layout-observation.json", imgui.LayoutEvidenceJson());
                window.Close();
            }
            if (UPilotEditorAutomationAcceptance.OwnedWindows(arguments, runId).Length != 0)
            { Fail("ACCEPTANCE_EDITOR_CLEANUP_UNVERIFIED", "An owned Editor automation fixture remains open."); return; }
            Succeed();
        }
    }
}
#endif
