// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CodingRiver.UPilot
{
    internal sealed class ScenePreparationException : InvalidOperationException
    {
        internal readonly ScenePreparationResultPayload Preparation;
        internal ScenePreparationException(ScenePreparationResultPayload preparation, Exception cause)
            : base(cause.Message, cause) { Preparation = preparation; }
    }

    internal sealed class ScenePolicyAuthorizationException : UnauthorizedAccessException
    {
        internal readonly string Policy;
        internal ScenePolicyAuthorizationException(string policy)
            : base("AUTOMATION_AUTHORIZATION_REQUIRED: scenePolicyExecution is not authorized in user settings; " +
                "policy=" + policy + ". No scene was saved or discarded. Enable this scope in Settings > User Settings > Agent Authorization, or resolve dirty scenes manually.")
        {
            Policy = policy;
        }
    }

    // ── M09 Scene DTOs ────────────────────────────────────────────────────────

    [Serializable]
    public class SceneCreateMessage
    {
        public string id;
        public string type;
        public string name;
        public SceneCreatePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class SceneCreatePayload
    {
        public string sceneName = "";
    }

    [Serializable]
    public class SceneOpenMessage
    {
        public string id;
        public string type;
        public string name;
        public SceneOpenPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class SceneOpenPayload
    {
        public string scenePath = "";
        public string mode = "single";
    }

    [Serializable]
    public class SceneSaveMessage
    {
        public string id;
        public string type;
        public string name;
        public SceneSavePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class SceneSavePayload
    {
        public string scenePath = "";
    }

    [Serializable]
    public class SceneLoadMessage
    {
        public string id;
        public string type;
        public string name;
        public SceneLoadPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class SceneLoadPayload
    {
        public string scenePath = "";
        public string mode = "additive";
    }

    [Serializable]
    public class SceneSetActiveMessage
    {
        public string id;
        public string type;
        public string name;
        public SceneSetActivePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class SceneSetActivePayload
    {
        public string scenePath = "";
    }

    [Serializable]
    public class SceneInfoPayload
    {
        public string scenePath;
        public string sceneName;
        public int buildIndex;
        public bool isLoaded;
        public bool isDirty;
        public int rootCount;
        public bool isActive;
    }

    [Serializable]
    public class SceneUnloadMessage
    {
        public string id;
        public string type;
        public string name;
        public SceneUnloadPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class SceneUnloadPayload
    {
        public string scenePath = "";
        public int removeScene; // 0 = false (keep), 1 = true (remove from hierarchy)
    }

    [Serializable]
    public class SceneListResultPayload
    {
        public List<SceneInfoPayload> scenes = new();
    }

    [Serializable] public class ScenePrepareMessage { public string id; public string type; public string name; public ScenePreparePayload payload; public long timestamp; public string sessionId; public string protocolVersion; }
    [Serializable] public class ScenePreparePayload { public string policy = "block"; }
    [Serializable] public class ScenePreparationItemPayload { public string scenePath = ""; public string sceneName = ""; public bool isActive; public string action = ""; public string savedPath = ""; }
    [Serializable] public class ScenePreparationResultPayload
    {
        public string policy = "block";
        public string action = "none";
        public bool prepared;
        public bool sideEffectsMayHaveOccurred;
        public ScenePreparationItemPayload[] items = Array.Empty<ScenePreparationItemPayload>();
        public SceneInfoPayload[] remainingDirtyScenes = Array.Empty<SceneInfoPayload>();
    }

    [Serializable]
    public class SceneEnsureTestMessage
    {
        public string id;
        public string type;
        public string name;
        public SceneEnsureTestPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class SceneEnsureTestPayload
    {
        /// <summary>Short name (e.g. upilot-test) or Assets/... path fragment; default upilot-test.</summary>
        public string sceneName = "";
        /// <summary>If set, takes precedence (must be under Assets/, .unity optional).</summary>
        public string scenePath = "";
    }

    [Serializable]
    public class SceneEnsureTestResultPayload
    {
        /// <summary>opened | created</summary>
        public string ensureAction = "";
        public SceneInfoPayload scene;
    }

    // ── M09 Scene Service ─────────────────────────────────────────────────────

    public sealed class UPilotSceneService
    {
        private readonly UPilotBridge _bridge;

        public UPilotSceneService(UPilotBridge bridge)
        {
            _bridge = bridge;
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register("scene.create",    HandleSceneCreateAsync);
            _bridge.Router.Register("scene.open",      HandleSceneOpenAsync);
            _bridge.Router.Register("scene.save",      HandleSceneSaveAsync);
            _bridge.Router.Register("scene.load",      HandleSceneLoadAsync);
            _bridge.Router.Register("scene.setActive", HandleSceneSetActiveAsync);
            _bridge.Router.Register("scene.list",      HandleSceneListAsync);
            _bridge.Router.Register("scene.prepareForAutomation", HandleScenePrepareForAutomationAsync);
            _bridge.Router.Register("scene.unload",    HandleSceneUnloadAsync);
            _bridge.Router.Register("scene.ensureTest", HandleSceneEnsureTestAsync);
        }

        private async Task HandleScenePrepareForAutomationAsync(string id, string json, CancellationToken token)
        {
            var payload = JsonUtility.FromJson<ScenePrepareMessage>(json)?.payload ?? new ScenePreparePayload();
            var authorization = UPilotUserPreferences.Current.AgentAuthorization;
            var tcs = new TaskCompletionSource<ScenePreparationResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { tcs.TrySetResult(PrepareForAutomation(payload.policy, authorization)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            try { await _bridge.SendResultAsync(id, "scene.prepareForAutomation", await tcs.Task, token); }
            catch (ScenePolicyAuthorizationException ex)
            {
                await _bridge.SendErrorAsync(id, "AUTOMATION_AUTHORIZATION_REQUIRED", ex.Message, token, "scene.prepareForAutomation",
                    new ErrorDetailPayload
                    {
                        stage = "scene_preparation", blockedReason = "ScenePolicyAuthorizationRequired",
                        nextAction = "Enable scenePolicyExecution in Settings > User Settings > Agent Authorization, or resolve dirty scenes manually.",
                        dirtyScenePolicy = ex.Policy, sideEffectsMayHaveOccurred = false, runnerStartAttempted = false,
                    }, exception: ex);
            }
            catch (ScenePreparationException ex)
            {
                await _bridge.SendErrorAsync(id, "SCENE_PREPARATION_FAILED", ex.Message, token, "scene.prepareForAutomation",
                    CreatePreparationErrorDetail(ex), exception: ex);
            }
            catch (Exception ex) { await _bridge.SendErrorAsync(id, "SCENE_PREPARATION_FAILED", ex.Message, token, "scene.prepareForAutomation", errorDetail: null, exception: ex); }
        }

        internal static void EnsureScenePolicyAuthorization(string requestedPolicy, bool hasDirtyScenes, UPilotAutomationAuthorizationConfig authorization)
        {
            var policy = UPilotSafetyConfig.NormalizeUnsavedScenePolicy(requestedPolicy);
            if (!hasDirtyScenes || policy == UPilotSafetyConfig.UnsavedScenePolicyBlock) return;
            if (!UPilotAutomationAuthorizationCatalog.Has(authorization, "scenePolicyExecution"))
                throw new ScenePolicyAuthorizationException(policy);
        }

        internal static ErrorDetailPayload CreatePreparationErrorDetail(ScenePreparationException error) => new ErrorDetailPayload
        {
            stage = "scene_preparation", runnerStartAttempted = false,
            sideEffectsMayHaveOccurred = error.Preparation.sideEffectsMayHaveOccurred,
            dirtyScenePolicy = error.Preparation.policy, dirtySceneAction = error.Preparation.action,
            scenePreparation = error.Preparation,
        };

        private static void ValidateReopenScene(string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            string absolute;
            if (path.StartsWith("Assets/", StringComparison.Ordinal))
                absolute = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Application.dataPath), path));
            else if (path.StartsWith("Packages/", StringComparison.Ordinal))
            {
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssetPath(path);
                if (package == null || !path.StartsWith(package.assetPath + "/", StringComparison.Ordinal))
                    throw new InvalidOperationException("Scene package is unavailable: " + path);
                absolute = Path.GetFullPath(Path.Combine(package.resolvedPath, path.Substring(package.assetPath.Length + 1)));
            }
            else throw new InvalidOperationException("Scene cannot be reopened from a project asset: " + path);
            if (!path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) || !File.Exists(absolute)
                || AssetDatabase.LoadAssetAtPath<SceneAsset>(path) == null)
                throw new InvalidOperationException("Scene cannot be reopened from disk: " + path);
        }

        /// <summary>Must run on Unity's main thread. Shared by Server preflight and FlowYamlClient.</summary>
        internal static ScenePreparationResultPayload PrepareForAutomation(string requestedPolicy, UPilotAutomationAuthorizationConfig authorization = null)
        {
            string policy = UPilotSafetyConfig.NormalizeUnsavedScenePolicy(requestedPolicy);
            var scenes = CaptureLoadedScenes();
            var dirty = scenes.Where(x => x.isDirty).ToArray();
            var result = new ScenePreparationResultPayload { policy = policy, prepared = dirty.Length == 0, action = dirty.Length == 0 ? "none" : "blocked" };
            if (dirty.Length == 0) return result;
            result.items = dirty.Select(x => new ScenePreparationItemPayload { scenePath = x.scenePath ?? "", sceneName = x.sceneName ?? "", isActive = x.isActive }).ToArray();
            if (policy == UPilotSafetyConfig.UnsavedScenePolicyBlock)
            {
                result.remainingDirtyScenes = dirty;
                return result;
            }

            EnsureScenePolicyAuthorization(policy, hasDirtyScenes: true, authorization: authorization ?? UPilotUserPreferences.Current.AgentAuthorization);

            bool sideEffects = false;
            Logger.Log("Scene", $"[UPilotSettings] Scene preparation started policy={policy} dirtyScenes={dirty.Length} loadedScenes={SceneManager.sceneCount}");
            try
            {
                if (policy == UPilotSafetyConfig.UnsavedScenePolicyAutoSave)
                {
                    int next = NextAutoSaveNumber();
                    foreach (var item in result.items)
                    {
                        var scene = string.IsNullOrEmpty(item.scenePath) ? FindLoadedUntitled(item.sceneName) : SceneManager.GetSceneByPath(item.scenePath);
                        if (!scene.IsValid()) throw new InvalidOperationException("Dirty scene was no longer loaded: " + item.sceneName);
                        string path = scene.path;
                        if (string.IsNullOrEmpty(path)) path = "Assets/UPilotAutoSave_" + next++ + ".unity";
                        sideEffects = true;
                        if (!EditorSceneManager.SaveScene(scene, path)) throw new InvalidOperationException("Could not save scene: " + path);
                        item.action = "saved"; item.savedPath = path; item.scenePath = path;
                    }
                    result.action = "autoSaved";
                }
                else
                {
                    // Validate the complete reopen set before discarding any scene changes.
                    foreach (var item in result.items) ValidateReopenScene(item.scenePath);
                    // Closing without save is the only way to make the Test Runner unable to show a save modal.
                    var activePath = SceneManager.GetActiveScene().path;
                    Scene fallbackScene = default;
                    var replaceAll = SceneManager.sceneCount == result.items.Length;
                    if (replaceAll)
                    {
                        // Additive creation is rejected when the sole dirty scene is untitled.
                        // Single replaces the dirty setup without saving; named scenes are then reloaded.
                        sideEffects = true;
                        fallbackScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                        foreach (var item in result.items) item.action = "closedWithoutSave";
                    }
                    foreach (var item in result.items)
                    {
                        var path = item.scenePath;
                        if (!replaceAll)
                        {
                            var scene = string.IsNullOrEmpty(path) ? FindLoadedUntitled(item.sceneName) : SceneManager.GetSceneByPath(path);
                            if (!scene.IsValid()) throw new InvalidOperationException("Dirty scene was no longer loaded: " + item.sceneName);
                            sideEffects = true;
                            if (!EditorSceneManager.CloseScene(scene, true)) throw new InvalidOperationException("Could not close dirty scene: " + item.sceneName);
                            item.action = "closedWithoutSave";
                        }
                        if (!string.IsNullOrEmpty(path)) EditorSceneManager.OpenScene(path, OpenSceneMode.Additive);
                        item.action = string.IsNullOrEmpty(path) ? "closedWithoutSave" : "reloadedFromDisk";
                    }
                    if (SceneManager.sceneCount == 0) EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                    if (!string.IsNullOrEmpty(activePath)) { var active = SceneManager.GetSceneByPath(activePath); if (active.IsValid()) SceneManager.SetActiveScene(active); }
                    if (fallbackScene.IsValid() && fallbackScene.isLoaded && SceneManager.sceneCount > 1)
                        EditorSceneManager.CloseScene(fallbackScene, true);
                    result.action = "ignored";
                }
                result.remainingDirtyScenes = CaptureLoadedScenes().Where(x => x.isDirty).ToArray();
                result.prepared = result.remainingDirtyScenes.Length == 0;
                result.sideEffectsMayHaveOccurred = sideEffects;
                if (!result.prepared) throw new InvalidOperationException("Scene preparation left dirty scenes.");
                Logger.Log("Scene", $"[UPilotSettings] Scene preparation completed policy={policy} action={result.action} scenes={result.items.Length}");
                return result;
            }
            catch (Exception error)
            {
                result.prepared = false;
                result.action = sideEffects ? "partiallyPrepared" : "preflightFailed";
                result.sideEffectsMayHaveOccurred = sideEffects;
                result.remainingDirtyScenes = CaptureLoadedScenes().Where(x => x.isDirty).ToArray();
                Logger.ReportFailure("SETTINGS", $"Scene preparation failed policy={policy} dirtyScenes={dirty.Length} remainingDirtyScenes={result.remainingDirtyScenes.Length} sideEffectsMayHaveOccurred={sideEffects}",
                    error, "scene-preparation", terminal: true);
                throw new ScenePreparationException(result, error);
            }
        }

        private static SceneInfoPayload[] CaptureLoadedScenes() => Enumerable.Range(0, SceneManager.sceneCount).Select(i => BuildSceneInfo(SceneManager.GetSceneAt(i))).ToArray();
        private static Scene FindLoadedUntitled(string name) => Enumerable.Range(0, SceneManager.sceneCount).Select(i => SceneManager.GetSceneAt(i)).FirstOrDefault(x => string.IsNullOrEmpty(x.path) && x.name == name);
        private static int NextAutoSaveNumber()
        {
            string directory = Application.dataPath; int max = 0;
            foreach (var file in System.IO.Directory.GetFiles(directory, "UPilotAutoSave_*.unity"))
            {
                var stem = System.IO.Path.GetFileNameWithoutExtension(file).Replace("UPilotAutoSave_", "");
                if (int.TryParse(stem, out int value)) max = Math.Max(max, value);
            }
            return max + 1;
        }

        // ── scene.ensureTest — empty test scene: open if asset exists, else create + save ──

        private async Task HandleSceneEnsureTestAsync(string id, string json, CancellationToken token)
        {
            var msg   = JsonUtility.FromJson<SceneEnsureTestMessage>(json);
            var payload = msg?.payload ?? new SceneEnsureTestPayload();

            var tcs = new TaskCompletionSource<SceneEnsureTestResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var path = ResolveEnsureTestScenePath(payload);
                    SceneEnsureTestResultPayload result;

                    if (System.IO.File.Exists(path))
                    {
                        var scene = EditorSceneManager.OpenScene(path, OpenSceneMode.Single);
                        result = new SceneEnsureTestResultPayload
                        {
                            ensureAction = "opened",
                            scene        = BuildSceneInfo(scene),
                        };
                    }
                    else
                    {
                        var dir = System.IO.Path.GetDirectoryName(path);
                        if (!string.IsNullOrEmpty(dir) && !System.IO.Directory.Exists(dir))
                            System.IO.Directory.CreateDirectory(dir);

                        var newScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
                        if (!EditorSceneManager.SaveScene(newScene, path))
                        {
                            tcs.TrySetException(new System.Exception($"保存空测试场景失败：{path}"));
                            return;
                        }

                        var active = SceneManager.GetActiveScene();
                        result = new SceneEnsureTestResultPayload
                        {
                            ensureAction = "created",
                            scene        = BuildSceneInfo(active),
                        };
                    }

                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "scene.ensureTest", result, token);
                Logger.Log("Scene", $"[Scene] ensureTest: {result.ensureAction} → {result.scene.scenePath}");
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SCENE_ENSURE_TEST_FAILED", ex.Message, token, "scene.ensureTest", errorDetail: null, exception: ex);
            }
        }

        private static string ResolveEnsureTestScenePath(SceneEnsureTestPayload payload)
        {
            if (!string.IsNullOrEmpty(payload.scenePath))
            {
                var p = payload.scenePath.Trim().Replace('\\', '/');
                if (!p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    p += ".unity";
                if (!p.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                    p = "Assets/" + p.TrimStart('/');
                return p;
            }

            var raw = string.IsNullOrEmpty(payload.sceneName) ? "upilot-test" : payload.sceneName.Trim();
            raw = raw.Replace('\\', '/');
            if (raw.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                return raw.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? raw : raw + ".unity";
            if (raw.Contains("/"))
            {
                var p = "Assets/" + raw.TrimStart('/');
                return p.EndsWith(".unity", StringComparison.OrdinalIgnoreCase) ? p : p + ".unity";
            }

            return "Assets/" + raw + ".unity";
        }

        // ── scene.create ──────────────────────────────────────────────────────

        private async Task HandleSceneCreateAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<SceneCreateMessage>(json);
            var sceneName = msg?.payload?.sceneName ?? "";

            var tcs = new TaskCompletionSource<SceneInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var newScene = EditorSceneManager.NewScene(NewSceneSetup.DefaultGameObjects, NewSceneMode.Single);
                    if (!string.IsNullOrEmpty(sceneName))
                    {
                        // Save to create the asset with the given name
                        var path = "Assets/" + sceneName;
                        if (!path.EndsWith(".unity"))
                            path += ".unity";
                        EditorSceneManager.SaveScene(newScene, path);
                    }
                    tcs.TrySetResult(BuildSceneInfo(newScene));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "scene.create", result, token);
                Logger.Log("Scene", $"[Scene] 新建场景: {result.sceneName}");
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SCENE_CREATE_FAILED", ex.Message, token, "scene.create", errorDetail: null, exception: ex);
            }
        }

        // ── scene.open ────────────────────────────────────────────────────────

        private async Task HandleSceneOpenAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<SceneOpenMessage>(json);
            var scenePath = msg?.payload?.scenePath ?? "";
            var modeStr = msg?.payload?.mode ?? "single";

            if (string.IsNullOrEmpty(scenePath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "scenePath 不能为空", token, "scene.open");
                return;
            }

            var openMode = ParseOpenSceneMode(modeStr);

            var tcs = new TaskCompletionSource<SceneInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    if (!System.IO.File.Exists(scenePath))
                    {
                        tcs.TrySetException(new Exception($"未找到指定的场景资源：{scenePath}"));
                        return;
                    }
                    var scene = EditorSceneManager.OpenScene(scenePath, openMode);
                    tcs.TrySetResult(BuildSceneInfo(scene));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "scene.open", result, token);
                Logger.Log("Scene", $"[Scene] 打开场景: {scenePath}");
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SCENE_OPEN_FAILED", ex.Message, token, "scene.open", errorDetail: null, exception: ex);
            }
        }

        // ── scene.save ────────────────────────────────────────────────────────

        internal static SceneInfoPayload SaveScene(string scenePath) => SaveSceneCommitted(scenePath, null);
        internal static SceneInfoPayload SaveSceneCommitted(string scenePath, Action guard)
        {
            var scene = string.IsNullOrEmpty(scenePath)
                ? SceneManager.GetActiveScene() : SceneManager.GetSceneByPath(scenePath);
            if (!scene.IsValid() || !scene.isLoaded)
                throw new InvalidOperationException($"未找到已加载的场景：{scenePath}");
            var savePath = string.IsNullOrEmpty(scenePath) ? scene.path : scenePath;
            guard?.Invoke(); if (!EditorSceneManager.SaveScene(scene, savePath))
                throw new InvalidOperationException($"保存场景失败：{savePath}");
            return BuildSceneInfo(scene);
        }

        private async Task HandleSceneSaveAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<SceneSaveMessage>(json);
            var scenePath = msg?.payload?.scenePath ?? "";

            var tcs = new TaskCompletionSource<SceneInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(SaveScene(scenePath));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "scene.save", result, token);
                Logger.Log("Scene", $"[Scene] 保存场景: {result.scenePath}");
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SCENE_SAVE_FAILED", ex.Message, token, "scene.save", errorDetail: null, exception: ex);
            }
        }

        // ── scene.load ────────────────────────────────────────────────────────

        private async Task HandleSceneLoadAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<SceneLoadMessage>(json);
            var scenePath = msg?.payload?.scenePath ?? "";
            var modeStr = msg?.payload?.mode ?? "additive";

            if (string.IsNullOrEmpty(scenePath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "scenePath 不能为空", token, "scene.load");
                return;
            }

            var openMode = ParseOpenSceneMode(modeStr);

            var tcs = new TaskCompletionSource<SceneInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    if (!System.IO.File.Exists(scenePath))
                    {
                        tcs.TrySetException(new Exception($"未找到指定的场景资源：{scenePath}"));
                        return;
                    }
                    var scene = EditorSceneManager.OpenScene(scenePath, openMode);
                    tcs.TrySetResult(BuildSceneInfo(scene));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "scene.load", result, token);
                Logger.Log("Scene", $"[Scene] 加载场景: {scenePath} (mode={modeStr})");
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SCENE_LOAD_FAILED", ex.Message, token, "scene.load", errorDetail: null, exception: ex);
            }
        }

        // ── scene.setActive ───────────────────────────────────────────────────

        /// <summary>Activate an already loaded scene without loading, saving or changing Editor mode.</summary>
        internal static SceneInfoPayload SetActiveScene(string scenePath)
        {
            if (string.IsNullOrWhiteSpace(scenePath)) throw new ArgumentException("scenePath is required.", nameof(scenePath));
            var scene = SceneManager.GetSceneByPath(scenePath);
            if (!scene.IsValid() || !scene.isLoaded)
                throw new Exception($"无法激活尚未加载的场景：{scenePath}");
            SceneManager.SetActiveScene(scene);
            return BuildSceneInfo(scene);
        }

        private async Task HandleSceneSetActiveAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<SceneSetActiveMessage>(json);
            var scenePath = msg?.payload?.scenePath ?? "";

            if (string.IsNullOrEmpty(scenePath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "scenePath 不能为空", token, "scene.setActive");
                return;
            }

            var tcs = new TaskCompletionSource<SceneInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(SetActiveScene(scenePath));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "scene.setActive", result, token);
                Logger.Log("Scene", $"[Scene] 设置激活场景: {scenePath}");
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SCENE_SET_ACTIVE_FAILED", ex.Message, token, "scene.setActive", errorDetail: null, exception: ex);
            }
        }

        // ── scene.list ────────────────────────────────────────────────────────

        private async Task HandleSceneListAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<SceneListResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var result = new SceneListResultPayload();
                    var activeScene = SceneManager.GetActiveScene();
                    int sceneCount = SceneManager.sceneCount;
                    for (int i = 0; i < sceneCount; i++)
                    {
                        var scene = SceneManager.GetSceneAt(i);
                        result.scenes.Add(BuildSceneInfo(scene));
                    }
                    tcs.TrySetResult(result);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "scene.list", result, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SCENE_LIST_FAILED", ex.Message, token, "scene.list", errorDetail: null, exception: ex);
            }
        }

        // ── scene.unload ──────────────────────────────────────────────────────

        private async Task HandleSceneUnloadAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<SceneUnloadMessage>(json);
            var p = msg?.payload ?? new SceneUnloadPayload();

            if (string.IsNullOrEmpty(p.scenePath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "scenePath 不能为空", token, "scene.unload");
                return;
            }

            var tcs = new TaskCompletionSource<SceneInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var scene = SceneManager.GetSceneByPath(p.scenePath);
                    if (!scene.IsValid())
                    {
                        tcs.TrySetException(new Exception($"场景无效或未找到：{p.scenePath}"));
                        return;
                    }

                    if (SceneManager.sceneCount <= 1)
                    {
                        tcs.TrySetException(new Exception("无法卸载唯一的场景"));
                        return;
                    }

                    bool removeScene = p.removeScene == 1;
                    var info = BuildSceneInfo(scene);

                    // CloseScene: if removeScene=true, removes from hierarchy; else just unloads
                    bool success = EditorSceneManager.CloseScene(scene, removeScene);
                    if (!success)
                    {
                        tcs.TrySetException(new Exception($"卸载场景失败：{p.scenePath}"));
                        return;
                    }

                    info.isLoaded = false;
                    tcs.TrySetResult(info);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "scene.unload", result, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SCENE_UNLOAD_FAILED", ex.Message, token, "scene.unload", errorDetail: null, exception: ex);
            }
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        public static SceneInfoPayload BuildSceneInfo(Scene scene)
        {
            var activeScene = SceneManager.GetActiveScene();
            return new SceneInfoPayload
            {
                scenePath  = scene.path,
                sceneName  = scene.name,
                buildIndex = scene.buildIndex,
                isLoaded   = scene.isLoaded,
                isDirty    = scene.isDirty,
                rootCount  = scene.isLoaded ? scene.rootCount : 0,
                isActive   = scene == activeScene,
            };
        }

        private static OpenSceneMode ParseOpenSceneMode(string mode)
        {
            if (string.Equals(mode, "additive", StringComparison.OrdinalIgnoreCase))
                return OpenSceneMode.Additive;
            if (string.Equals(mode, "additivewithoutaloadling", StringComparison.OrdinalIgnoreCase))
                return OpenSceneMode.AdditiveWithoutLoading;
            return OpenSceneMode.Single;
        }
    }
}
