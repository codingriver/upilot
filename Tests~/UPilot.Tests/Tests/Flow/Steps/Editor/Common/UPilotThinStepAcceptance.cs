#if UNITY_EDITOR && UPILOT
using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.Flow.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Acceptance
{
    /// <summary>Pure plan builder and run-owned fixtures. The ordinary Step executor owns all sequencing.</summary>
    public static class UPilotThinStepAcceptance
    {
        private const string Prefix = "CodingRiver.UPilot.Acceptance.Thin.";
        private const string ScriptPath = "Packages/io.github.codingriver.upilot.tests/Tests/Flow/Steps/Editor/Common/UPilotThinStepAcceptance.cs";
        internal const string Title = "UPilot Thin Steps";
        internal static string ScenePath(string token) => "Assets/UPilotTestWorkspace/thin-" + token + ".unity";
        private static string Quote(string text) => FlowValue.String(text).valueJson;
        private static FlowStepItem Item(string id, string step, string arguments, string phase = "Normal", double timeout = 20) => new()
        { instanceId = id, stepId = step, arguments = FlowAcceptancePlans.Arguments(step, arguments), phase = phase, timeoutSeconds = timeout, cleanupTimeoutSeconds = 10, pollIntervalSeconds = .1 };

        public static string BuildPlanJson()
        {
            string token = Guid.NewGuid().ToString("N");
            string target = "\"windowType\":" + Quote(typeof(UPilotEditorAutomationToolkitWindow).FullName) + ",\"windowTitle\":" + Quote(Title);
            return FlowAcceptancePlans.Build(new FlowStepPlan { steps = new[]
            {
                Item("prepare", "acceptance.thin_prepare", token),
                Item("ready", "upilot.editor_wait", "{" + target + ",\"elementName\":\"receiver\",\"condition\":\"interactable\"}"),
                Item("input-idle", "acceptance.thin_wait_input_idle", "", timeout: 5),
                Item("focus", "upilot.ensure_focus", "{\"target\":{" + target + ",\"elementName\":\"receiver\"},\"requireOsForeground\":true,\"requireUnityViewFocus\":true,\"requireControlFocus\":true}"),
                Item("key", "upilot.editor_keypress", "{" + target + ",\"elementName\":\"receiver\",\"keyCode\":\"F8\"}"),
                Item("scroll", "upilot.editor_scroll", "{" + target + ",\"elementName\":\"receiver\",\"scrollDeltaX\":1,\"scrollDeltaY\":2}"),
                Item("input-observed", "acceptance.thin_observe", token + "|input"),
                Item("settle", "upilot.wait_seconds", "0.25"),
                Item("still-single", "acceptance.thin_observe", token + "|input"),
                Item("select", "upilot.selection_set", "{\"assetPaths\":[" + Quote(ScriptPath) + "]}"),
                Item("selected", "upilot.selection_assert", "{\"selectionCount\":1,\"assetPaths\":[" + Quote(ScriptPath) + "],\"gameObjectIds\":[]}"),
                Item("clear", "upilot.selection_clear", "{}"),
                Item("cleared", "upilot.selection_assert", "{\"selectionCount\":0,\"assetPaths\":[],\"gameObjectIds\":[]}"),
                Item("active", "upilot.scene_set_active", "{\"scenePath\":" + Quote(ScenePath(token)) + "}"),
                Item("active-observed", "acceptance.thin_observe", token + "|scene"),
                Item("restore-active", "acceptance.thin_restore_active", token),
                Item("enter", "upilot.enter_play_mode", "", timeout:180),
                Item("pause", "upilot.pause_play_mode", "{}"),
                Item("pause-observed", "acceptance.thin_observe", token + "|pause"),
                Item("pause-again", "upilot.pause_play_mode", "{}"),
                Item("pause-again-observed", "acceptance.thin_observe", token + "|pause"),
                Item("resume", "upilot.resume_play_mode", "{}"),
                Item("resume-observed", "acceptance.thin_observe", token + "|play"),
                Item("resume-again", "upilot.resume_play_mode", "{}"),
                Item("resume-again-observed", "acceptance.thin_observe", token + "|play"),
                Item("exit", "upilot.enter_edit_mode", "", timeout:180),
                Item("finally-edit", "upilot.enter_edit_mode", "", "Finally", 180),
                Item("cleanup", "acceptance.thin_cleanup", token, "Finally"),
            } });
        }
        internal static void ValidateToken(string token)
        { if (token == null || token.Length != 32 || token.Any(c => !Uri.IsHexDigit(c))) throw new FormatException("Expected a fixture token."); }

        [Serializable] internal sealed class SavedState
        {
            public string runId, token, originalScenePath;
            public ulong[] selectedIds;
            public string[] selectedGlobalIds;
            public ulong activeId;
            public string activeGlobalId;
            public string ownedSceneHandle;
            public bool ownsScene;
        }
        private static void Save(SavedState state) => SessionState.SetString(Prefix + state.token, JsonUtility.ToJson(state));
        internal static SavedState Read(string runId, string token, bool allowMissing = false)
        {
            ValidateToken(token);
            string json = SessionState.GetString(Prefix + token, "");
            if (json == "" && allowMissing) return null;
            var state = json == "" ? null : JsonUtility.FromJson<SavedState>(json);
            if (state == null || state.runId != runId || state.token != token || string.IsNullOrEmpty(runId))
                throw new InvalidOperationException("The original fixture owner is missing or does not match.");
            return state;
        }
        internal static UPilotEditorAutomationToolkitWindow Window(string runId, string token)
        {
            var windows = Resources.FindObjectsOfTypeAll<UPilotEditorAutomationToolkitWindow>().Where(w => w.OwnerRunId == runId && w.Token == token).ToArray();
            if (windows.Length != 1) throw new InvalidOperationException("The original input window is missing or ambiguous.");
            return windows[0];
        }
        internal static void Prepare(string runId, string token)
        {
            AcceptanceWorkspace.Ensure();
            ValidateToken(token);
            if (string.IsNullOrEmpty(runId) || SessionState.GetString(Prefix + token, "") != "" || Resources.FindObjectsOfTypeAll<UPilotEditorAutomationToolkitWindow>().Any(window => window.titleContent.text == Title))
                throw new InvalidOperationException("An existing fixture cannot be adopted or overwritten.");
            if (EditorApplication.isPlayingOrWillChangePlaymode || EditorApplication.isPaused)
                throw new InvalidOperationException("Explicit Play acceptance must begin in EditMode.");
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                var scene = SceneManager.GetSceneAt(i);
                if (scene.isDirty || string.IsNullOrEmpty(scene.path)) throw new InvalidOperationException("Acceptance requires already saved, clean scenes; user scenes are never saved by this fixture.");
            }
            string originalScene = SceneManager.GetActiveScene().path;
            if (EditorSceneManager.playModeStartScene != null && AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene) != originalScene)
                throw new InvalidOperationException("A different configured Play startup scene requires explicit handling.");
            if (!AssetDatabase.IsValidFolder("Assets/UPilotTestWorkspace") || AssetDatabase.LoadMainAssetAtPath(ScenePath(token)) != null)
                throw new InvalidOperationException("The existing Temp folder and a fresh owned scene path are required.");
            var selected = Selection.objects;
            var state = new SavedState { runId = runId, token = token, originalScenePath = originalScene,
                selectedIds = selected.Select(UPilotEntityIds.ToWireId).ToArray(),
                selectedGlobalIds = selected.Select(o => GlobalObjectId.GetGlobalObjectIdSlow(o).ToString()).ToArray(),
                activeId = UPilotEntityIds.ToWireId(Selection.activeObject),
                activeGlobalId = Selection.activeObject == null ? "" : GlobalObjectId.GetGlobalObjectIdSlow(Selection.activeObject).ToString() };
            Save(state);
            var owned = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            state.ownedSceneHandle = FlowTargetService.SceneId(owned); state.ownsScene = true; Save(state);
            if (!EditorSceneManager.SaveScene(owned, ScenePath(token))) throw new InvalidOperationException("Saving the owned fixture scene failed.");
            RestoreActive(state);
            var window = ScriptableObject.CreateInstance<UPilotEditorAutomationToolkitWindow>();
            window.OwnerRunId = runId; window.Token = token;
            window.ShowInput();
            window.SetFixtureTitle(Title);
            FlowFixtureWindowPlacement.ShowUtility(window, UPilotEditorAutomationToolkitWindow.OpeningSize);
        }
        internal static void RestoreActive(SavedState state)
        {
            var original = SceneManager.GetSceneByPath(state.originalScenePath);
            if (!original.IsValid() || !original.isLoaded)
                throw new InvalidOperationException("The original loaded active scene is unavailable.");
            if (SceneManager.GetActiveScene() != original) SceneManager.SetActiveScene(original);
            if (SceneManager.GetActiveScene() != original)
                throw new InvalidOperationException("The original loaded active scene could not be restored.");
        }
        private static Object Resolve(ulong wireId, string globalId)
        {
            if (wireId == 0) return null;
            Object found = null;
            if (GlobalObjectId.TryParse(globalId, out var identity)) found = GlobalObjectId.GlobalObjectIdentifierToObjectSlow(identity);
            if (found == null)
            {
                found = UPilotEntityIds.ObjectFromWireId(wireId);
                if (found != null && GlobalObjectId.GetGlobalObjectIdSlow(found).ToString() != globalId) found = null;
            }
            if (found == null) throw new InvalidOperationException("An original selected object is unavailable; restoration is unverified.");
            return found;
        }
        internal static void Cleanup(string runId, string token)
        {
            var state = Read(runId, token, true); if (state == null) return;
            if (EditorApplication.isPlayingOrWillChangePlaymode) throw new InvalidOperationException("Explicit enter_edit_mode must complete before cleanup.");
            RestoreActive(state);
            var original = state.selectedIds.Select((id, i) => Resolve(id, state.selectedGlobalIds[i])).ToArray();
            var active = Resolve(state.activeId, state.activeGlobalId);
            Selection.objects = original; Selection.activeObject = active;
            if (!Selection.objects.Select(UPilotEntityIds.ToWireId).OrderBy(id => id).SequenceEqual(original.Select(UPilotEntityIds.ToWireId).OrderBy(id => id)) || Selection.activeObject != active) throw new InvalidOperationException("Original selection restoration was not verified.");
            foreach (var window in Resources.FindObjectsOfTypeAll<UPilotEditorAutomationToolkitWindow>().Where(w => w.OwnerRunId == runId && w.Token == token)) window.Close();
            if (Resources.FindObjectsOfTypeAll<UPilotEditorAutomationToolkitWindow>().Any(w => w.OwnerRunId == runId && w.Token == token)) throw new InvalidOperationException("An owned window remains open.");
            if (state.ownsScene)
            {
                var owned = SceneManager.GetSceneByPath(ScenePath(token));
                if (!owned.IsValid()) owned = Enumerable.Range(0, SceneManager.sceneCount).Select(SceneManager.GetSceneAt).FirstOrDefault(s => FlowTargetService.SceneId(s) == state.ownedSceneHandle);
                if (owned.IsValid() && owned.isLoaded)
                {
                    if (owned.path != ScenePath(token) && owned.path != "") throw new InvalidOperationException("The original owned scene identity no longer matches.");
                    if (!EditorSceneManager.CloseScene(owned, true)) throw new InvalidOperationException("The owned scene could not be closed.");
                }
                if (AssetDatabase.LoadMainAssetAtPath(ScenePath(token)) != null && !AssetDatabase.DeleteAsset(ScenePath(token))) throw new InvalidOperationException("The owned scene asset could not be deleted.");
                if (SceneManager.GetSceneByPath(ScenePath(token)).isLoaded || AssetDatabase.LoadMainAssetAtPath(ScenePath(token)) != null) throw new InvalidOperationException("Owned scene release was not verified.");
            }
            SessionState.EraseString(Prefix + token);
        }
    }

    public abstract class ThinFixtureStep : AcceptanceCommittedStepBase
    {
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments)
        { try { UPilotThinStepAcceptance.ValidateToken(arguments); return ValidationOk(); } catch (FormatException e) { return ValidationError("ACCEPTANCE_THIN_ARGUMENT_INVALID", e.Message); } }
    }
    [FlowStep("acceptance.thin_prepare", Subtitle = "准备轻量步骤验收", Description = "捕获原始状态，并创建属于本次运行的小型编辑器夹具。")]
    public sealed class ThinPrepareStep : ThinFixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        { UPilotThinStepAcceptance.Prepare(runId, arguments); Succeed(); }
    }
    [FlowStep("acceptance.thin_restore_active", Subtitle = "恢复验收对象激活状态", Description = "在显式进入 PlayMode 前恢复原始活动场景。")]
    public sealed class ThinRestoreActiveStep : ThinFixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        { UPilotThinStepAcceptance.RestoreActive(UPilotThinStepAcceptance.Read(runId, arguments)); Succeed(); }
    }
    [FlowStep("acceptance.thin_observe", Subtitle = "检查轻量步骤执行结果", Description = "读取实际事件次数、活动场景，或显式的 PlayMode 与暂停状态。")]
    public sealed class ThinObserveStep : AcceptanceCommittedStepBase
    {
        private static string[] Parse(string arguments)
        {
            var parts = (arguments ?? "").Split('|');
            if (parts.Length != 2 || !new[] { "input", "scene", "pause", "play" }.Contains(parts[1])) throw new FormatException("Expected token|input, token|scene, token|pause or token|play.");
            UPilotThinStepAcceptance.ValidateToken(parts[0]); return parts;
        }
        protected override string ValidateArgument(string runId, string instanceId, string contextJson, string arguments)
        { try { Parse(arguments); return ValidationOk(); } catch (FormatException e) { return ValidationError("ACCEPTANCE_THIN_ARGUMENT_INVALID", e.Message); } }
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        {
            var parts = Parse(arguments); var state = UPilotThinStepAcceptance.Read(runId, parts[0]);
            bool matched;
            if (parts[1] == "input")
            {
                var window = UPilotThinStepAcceptance.Window(runId, parts[0]);
                matched = window.PointerDowns == 0 && window.KeyDowns == 1 && window.KeyUps == 1 && window.Wheels == 1 && window.Delta == new Vector2(1, 2);
                WriteJsonArtifact(runId, instanceId, "thin-input-observation", "thin-input-observation.json", JsonUtility.ToJson(new Evidence { pointerDowns = window.PointerDowns, keyDowns = window.KeyDowns, keyUps = window.KeyUps, wheels = window.Wheels, delta = window.Delta }));
            }
            else if (parts[1] == "scene") matched = SceneManager.GetActiveScene().path == UPilotThinStepAcceptance.ScenePath(state.token);
            else matched = EditorApplication.isPlaying && EditorApplication.isPaused == (parts[1] == "pause");
            if (!matched) { Fail("ACCEPTANCE_THIN_OBSERVATION_FAILED", "Actual fixture state did not match " + parts[1] + "."); return; }
            Succeed();
        }
        [Serializable] private sealed class Evidence { public int pointerDowns, keyDowns, keyUps, wheels; public Vector2 delta; }
    }
    [FlowStep("acceptance.thin_cleanup", Subtitle = "清理轻量步骤验收", Description = "恢复原始状态，并验证本次运行拥有的窗口和场景已释放。")]
    public sealed class ThinCleanupStep : ThinFixtureStep
    {
        protected override void Apply(string runId, string instanceId, string contextJson, string arguments)
        { UPilotThinStepAcceptance.Cleanup(runId, arguments); Succeed(); }
    }
    [FlowStep("acceptance.thin_wait_input_idle", Subtitle = "等待桌面按键释放", Description = "只轮询 Windows 虚拟键状态，不发送输入；最多等待 2 秒，仍被占用则失败。")]
    public sealed class ThinWaitInputIdleStep : FlowReadOnlyStepBase, IFlowStepMetadataProvider
    {
        private const double WaitSeconds = 2;
        private double _deadline;
        public FlowStepMetadata DescribeMetadata() => new() {
            argumentEncoding = "json",
            argumentSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            inputSchema = "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
            outputSchema = "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}",
            allowedModes = new[] { "edit", "play", "pause" },
            requirements = new[] { "authoritativeEditor" },
            readOnly = true, recoverySupport = "unsupported"
        };
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            _deadline = UnityEditor.EditorApplication.timeSinceStartup + WaitSeconds;
            if (NoKeyHeld()) Succeed();
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!IsRunning) return base.Poll(runId, instanceId, contextJson, arguments);
            if (NoKeyHeld()) Succeed();
            else if (UnityEditor.EditorApplication.timeSinceStartup >= _deadline)
                Fail("THIN_INPUT_NOT_IDLE", "A desktop key remained held while waiting for input idle.");
            return base.Poll(runId, instanceId, contextJson, arguments);
        }
        private static bool NoKeyHeld()
        {
#if UNITY_EDITOR_WIN
            for (int key = 1; key < 256; key++)
                if ((GetAsyncKeyState(key) & 0x8000) != 0) return false;
#endif
            return true;
        }
#if UNITY_EDITOR_WIN
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);
#endif
    }
}
#endif
