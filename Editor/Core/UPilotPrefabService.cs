// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // ── DTOs ────────────────────────────────────────────────────────────────────

    [Serializable] public class PrefabCreateMessage       { public PrefabCreatePayload payload; }
    [Serializable] public class PrefabCreatePayload       { public ulong sourceGameObjectId; public string prefabPath = ""; }

    [Serializable] public class PrefabInstantiateMessage   { public PrefabInstantiatePayload payload; }
    [Serializable] public class PrefabInstantiatePayload   { public string prefabPath = ""; public ulong parentId; }

    [Serializable] public class PrefabPathMessage          { public PrefabPathPayload payload; }
    [Serializable] public class PrefabPathPayload          { public string prefabPath = ""; }

    [Serializable]
    public class PrefabResultPayload
    {
        public ulong  instanceId;
        public string prefabPath;
        public string name;
    }

    [Serializable]
    public class PrefabStatusPayload
    {
        public bool isInPrefabMode;
        public string currentPrefabPath;
    }

    // ── Service ─────────────────────────────────────────────────────────────────

    public class UPilotPrefabService
    {
        private readonly UPilotBridge _bridge;

        public UPilotPrefabService(UPilotBridge bridge) { _bridge = bridge; }

        public void RegisterCommands()
        {
            _bridge.Router.Register("prefab.create",      HandleCreateAsync);
            _bridge.Router.Register("prefab.instantiate",  HandleInstantiateAsync);
            _bridge.Router.Register("prefab.open",         HandleOpenAsync);
            _bridge.Router.Register("prefab.close",        HandleCloseAsync);
            _bridge.Router.Register("prefab.save",         HandleSaveAsync);
            _bridge.Router.Register("prefab.patch",        HandlePatchAsync);
        }

        private async Task HandlePatchAsync(string id, string json, CancellationToken token)
        {
            var request = JsonUtility.FromJson<PrefabPatchMessage>(json)?.payload ?? new PrefabPatchPayload();
            var completion = new TaskCompletionSource<PrefabPatchResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try { completion.SetResult(UPilotPrefabPatchService.Patch(request)); }
                catch (Exception ex) { completion.SetException(ex); }
            });
            try { await _bridge.SendResultAsync(id, "prefab.patch", await completion.Task, token); }
            catch (Exception ex) { await _bridge.SendErrorAsync(id, "PREFAB_PATCH_FAILED", ex.Message, token, "prefab.patch", errorDetail: null, exception: ex); }
        }

        // ── prefab.create ───────────────────────────────────────────────────────

        internal static GameObject CreatePrefab(PrefabCreatePayload p, bool strict = false, Action beforeMutation = null) => CreatePrefabCommitted(p, strict, beforeMutation, null);
        internal static GameObject CreatePrefabCommitted(PrefabCreatePayload p, bool strict, Action beforeMutation, Action guard, Action<UnityEngine.Object> onCreated = null)
        {
            if (p == null) throw new ArgumentNullException(nameof(p));
            var go = UPilotEntityIds.GameObjectFromWireId(p.sourceGameObjectId);
            if (go == null) throw new Exception($"GameObject not found: {p.sourceGameObjectId}");
            string dir = System.IO.Path.GetDirectoryName(p.prefabPath);
            if (strict)
            {
                Flow.FlowTargetService.RequireOrdinaryScene(go);
                UPilotAssetService.ValidateStepAssetPath(p.prefabPath);
                if (!p.prefabPath.EndsWith(".prefab", StringComparison.Ordinal))
                    throw new ArgumentException("Expected an exact Assets/*.prefab path.");
                if (UPilotAssetService.ReadStepAsset(p.prefabPath, true) != null)
                    throw new InvalidOperationException("The destination prefab already exists.");
                string parentPath = p.prefabPath.Substring(0, p.prefabPath.LastIndexOf('/'));
                if (!AssetDatabase.IsValidFolder(parentPath))
                    throw new InvalidOperationException("The destination parent folder must already exist.");
                if (parentPath != "Assets") UPilotAssetService.ReadStepAsset(parentPath);
                foreach (var child in go.GetComponentsInChildren<Transform>(true))
                    if (PrefabUtility.IsPartOfPrefabInstance(child.gameObject)
                        || PrefabUtility.GetPrefabAssetType(child.gameObject) != PrefabAssetType.NotAPrefab)
                        throw new InvalidOperationException("Only ordinary scene objects without prefab instances or nested prefabs can be saved by this Step.");
            }
            else if (!string.IsNullOrEmpty(dir) && !AssetDatabase.IsValidFolder(dir))
                EnsureFolder(dir);

            beforeMutation?.Invoke();
            bool success;
            guard?.Invoke(); var prefab = PrefabUtility.SaveAsPrefabAsset(go, p.prefabPath, out success);
            if (!success || prefab == null) throw new Exception($"Failed to create prefab at: {p.prefabPath}");
            onCreated?.Invoke(prefab); guard?.Invoke();
            if (strict) AssetDatabase.SaveAssetIfDirty(prefab); else AssetDatabase.SaveAssets();
            if (strict && (AssetDatabase.GetAssetPath(prefab) != p.prefabPath
                || PrefabUtility.GetPrefabAssetType(prefab) != PrefabAssetType.Regular
                || AssetDatabase.LoadAssetAtPath<GameObject>(p.prefabPath) != prefab))
                throw new InvalidOperationException("Created prefab readback did not match the requested regular prefab asset.");
            return prefab;
        }

        private async Task HandleCreateAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<PrefabCreateMessage>(json);
            var p   = msg?.payload ?? new PrefabCreatePayload();

            if (p.sourceGameObjectId == 0 || string.IsNullOrEmpty(p.prefabPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "sourceGameObjectId and prefabPath are required.", token, "prefab.create");
                return;
            }

            var tcs = new TaskCompletionSource<PrefabResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var prefab = CreatePrefab(p);
                    tcs.SetResult(new PrefabResultPayload
                    {
                        instanceId = UPilotEntityIds.ToWireId(prefab),
                        prefabPath = p.prefabPath,
                        name       = prefab.name,
                    });
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "prefab.create", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "PREFAB_CREATE_FAILED", ex.Message, token, "prefab.create", errorDetail: null, exception: ex);
            }
        }

        // ── prefab.instantiate ──────────────────────────────────────────────────

        internal static GameObject InstantiatePrefab(PrefabInstantiatePayload request, bool strict = false) => InstantiatePrefabCommitted(request, strict, null);
        internal static GameObject InstantiatePrefabCommitted(PrefabInstantiatePayload request, bool strict, Action guard, Action<GameObject> onCreated = null)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrEmpty(request.prefabPath))
                throw new ArgumentException("prefabPath is required.", nameof(request));
            var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(request.prefabPath);
            if (prefab == null) throw new InvalidOperationException($"Prefab not found at: {request.prefabPath}");
            var parent = request.parentId == 0 ? null : UPilotEntityIds.GameObjectFromWireId(request.parentId);
            if (strict && request.parentId != 0 && parent == null)
                throw new InvalidOperationException($"Parent GameObject not found: {request.parentId}");
            guard?.Invoke(); var instance = PrefabUtility.InstantiatePrefab(prefab) as GameObject;
            if (instance == null)
                throw new InvalidOperationException($"Failed to instantiate prefab: {request.prefabPath}");
            onCreated?.Invoke(instance);
            if (parent != null) { guard?.Invoke(); instance.transform.SetParent(parent.transform, true); }
            guard?.Invoke(); Undo.RegisterCreatedObjectUndo(instance, "Instantiate Prefab");
            return instance;
        }

        private async Task HandleInstantiateAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<PrefabInstantiateMessage>(json);
            var p   = msg?.payload ?? new PrefabInstantiatePayload();

            if (string.IsNullOrEmpty(p.prefabPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "prefabPath is required.", token, "prefab.instantiate");
                return;
            }

            var tcs = new TaskCompletionSource<PrefabResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var instance = InstantiatePrefab(p);
                    tcs.TrySetResult(new PrefabResultPayload
                    {
                        instanceId = UPilotEntityIds.ToWireId(instance),
                        prefabPath = p.prefabPath,
                        name = instance.name,
                    });
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "prefab.instantiate", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "PREFAB_INSTANTIATE_FAILED", ex.Message, token, "prefab.instantiate", errorDetail: null, exception: ex);
            }
        }

        // ── prefab.open ─────────────────────────────────────────────────────────

        private async Task HandleOpenAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<PrefabPathMessage>(json);
            var p   = msg?.payload ?? new PrefabPathPayload();

            if (string.IsNullOrEmpty(p.prefabPath))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PARAMS", "prefabPath is required.", token, "prefab.open");
                return;
            }

            var tcs = new TaskCompletionSource<bool>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(p.prefabPath);
                    if (prefab == null)
                    {
                        tcs.SetException(new Exception($"Prefab not found at: {p.prefabPath}"));
                        return;
                    }

                    AssetDatabase.OpenAsset(prefab);
                    tcs.SetResult(true);
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                await tcs.Task;
                var payload = new PrefabStatusPayload
                {
                    isInPrefabMode   = true,
                    currentPrefabPath = p.prefabPath,
                };
                await _bridge.SendResultAsync(id, "prefab.open", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "PREFAB_OPEN_FAILED", ex.Message, token, "prefab.open", errorDetail: null, exception: ex);
            }
        }

        // ── prefab.close ────────────────────────────────────────────────────────

        private async Task HandleCloseAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<bool>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var stage = PrefabStageUtility.GetCurrentPrefabStage();
                    if (stage == null)
                    {
                        tcs.SetResult(false); // Not in prefab mode
                        return;
                    }

                    // Go back to main stage
                    StageUtility.GoToMainStage();
                    tcs.SetResult(true);
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                await tcs.Task;
                var payload = new PrefabStatusPayload
                {
                    isInPrefabMode    = false,
                    currentPrefabPath = "",
                };
                await _bridge.SendResultAsync(id, "prefab.close", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "PREFAB_CLOSE_FAILED", ex.Message, token, "prefab.close", errorDetail: null, exception: ex);
            }
        }

        // ── prefab.save ─────────────────────────────────────────────────────────

        private async Task HandleSaveAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<AssetMutationResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var stage = PrefabStageUtility.GetCurrentPrefabStage();
                    if (stage == null)
                    {
                        tcs.SetException(new Exception("Not in Prefab editing mode."));
                        return;
                    }

                    tcs.SetResult(SavePrefabStage(stage));
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                await _bridge.SendResultAsync(id, "prefab.save", await tcs.Task, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "PREFAB_SAVE_FAILED", ex.Message, token, "prefab.save", errorDetail: null, exception: ex);
            }
        }

        // ── Helpers ─────────────────────────────────────────────────────────────

        internal static AssetMutationResultPayload SavePrefabStage(PrefabStage stage)
        {
            if (stage == null)
                throw new InvalidOperationException("Not in Prefab editing mode.");
            var root = stage.prefabContentsRoot;
            if (root == null)
                throw new InvalidOperationException("Prefab stage has no root object.");

            var path = stage.assetPath;
            var guid = AssetDatabase.AssetPathToGUID(path);
            PrefabUtility.SaveAsPrefabAsset(root, path, out var success);
            if (!success)
                throw new InvalidOperationException($"Failed to save prefab: {path}");
            AssetDatabase.SaveAssets();

            var result = UPilotAssetService.BuildAssetMutationResult("prefab.save", path, path, guid);
            result.guidPreserved = string.Equals(guid, result.destinationGuid, StringComparison.Ordinal);
            if (!result.verified || !result.guidPreserved)
                throw new InvalidOperationException($"Saved prefab could not be verified: {path}");
            return result;
        }

        private static void EnsureFolder(string folderPath)
        {
            // Recursively create folders under Assets/
            if (AssetDatabase.IsValidFolder(folderPath)) return;

            string parent = System.IO.Path.GetDirectoryName(folderPath)?.Replace('\\', '/');
            string name   = System.IO.Path.GetFileName(folderPath);

            if (!string.IsNullOrEmpty(parent) && !AssetDatabase.IsValidFolder(parent))
                EnsureFolder(parent);

            AssetDatabase.CreateFolder(parent, name);
        }
    }
}
