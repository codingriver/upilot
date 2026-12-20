// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // ── M08 GameObject DTOs ─────────────────────────────────────────────────

    [Serializable]
    public class GameObjectCreateMessage
    {
        public string id;
        public string type;
        public string name;
        public GameObjectCreatePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class GameObjectCreatePayload
    {
        public string name = "New GameObject";
        public ulong parentId;
        public string primitiveType = "";
    }

    [Serializable]
    public class GameObjectFindMessage
    {
        public string id;
        public string type;
        public string name;
        public GameObjectFindPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class GameObjectFindPayload
    {
        public string name = "";
        public string tag = "";
        public ulong instanceId;
        public string componentType = "";
        public bool includeInactive = true;
        public bool includeHidden;
        public int limit = 100;
    }

    [Serializable]
    public class GameObjectModifyMessage
    {
        public string id;
        public string type;
        public string name;
        public GameObjectModifyPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class GameObjectModifyPayload
    {
        public ulong instanceId;
        public string name;
        public string tag;
        public int layer = -1;        // -1 = not set
        public int activeSelf = -1;    // -1 = not set, 0 = false, 1 = true (JsonUtility lacks nullable bool)
        public int isStatic = -1;      // -1 = not set, 0 = false, 1 = true
        public ulong parentId;         // 0 = not set (no reparent)
    }

    [Serializable]
    public class GameObjectDeleteMessage
    {
        public string id;
        public string type;
        public string name;
        public GameObjectDeletePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class GameObjectDeletePayload
    {
        public ulong instanceId;
    }

    [Serializable]
    public class GameObjectDeleteTargetPayload
    {
        public ulong instanceId;
        public string name;
        public string hierarchyPath;
        public string sceneName;
        public string scenePath;
    }

    [Serializable]
    public class GameObjectDeleteResultPayload
    {
        public bool ok;
        public string operation;
        public GameObjectDeleteTargetPayload target;
        public bool beforeExists;
        public bool afterExists;
        public bool businessEffectVerified;
        public bool sceneDirty;
        public bool saveRequired;
        public bool sideEffectsMayHaveOccurred;
    }

    [Serializable]
    public class GameObjectMoveMessage
    {
        public string id;
        public string type;
        public string name;
        public GameObjectMovePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class GameObjectMovePayload
    {
        public ulong instanceId;
        public Vec3Payload position;
        public Vec3Payload rotation;
        public Vec3Payload scale;
    }

    [Serializable]
    public class GameObjectDuplicateMessage
    {
        public string id;
        public string type;
        public string name;
        public GameObjectDuplicatePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class GameObjectDuplicatePayload
    {
        public ulong instanceId;
    }

    [Serializable]
    public class Vec3Payload
    {
        public float x;
        public float y;
        public float z;
    }

    [Serializable]
    public class GameObjectInfoPayload
    {
        public ulong instanceId;
        public string name;
        public string tag;
        public int layer;
        public bool activeSelf;
        public bool isStatic;
        public ulong parentId;
        public string hierarchyPath;
        public int hideFlags;
        public string hideFlagsName;
        public string sceneName;
        public string scenePath;
        public ulong sceneHandle;
        public List<string> componentTypes = new();
        public TransformPayload transform;
    }

    [Serializable]
    public class TransformPayload
    {
        public Vec3Payload position;
        public Vec3Payload rotation;
        public Vec3Payload scale;
    }

    [Serializable]
    public class GameObjectFindResultPayload
    {
        public List<GameObjectInfoPayload> gameObjects = new();
        public bool includeHidden;
        public bool exactInstanceIdLookup;
        public bool truncated;
        public int returnedCount;
        public int matchedAtLeast;
    }

    // ── M08 GameObject Service ──────────────────────────────────────────────

    public sealed class UPilotGameObjectService
    {
        private readonly UPilotBridge _bridge;

        public UPilotGameObjectService(UPilotBridge bridge)
        {
            _bridge = bridge;
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register("gameobject.create", HandleCreateAsync);
            _bridge.Router.Register("gameobject.find", HandleFindAsync);
            _bridge.Router.Register("gameobject.modify", HandleModifyAsync);
            _bridge.Router.Register("gameobject.delete", HandleDeleteAsync);
            _bridge.Router.Register("gameobject.move", HandleMoveAsync);
            _bridge.Router.Register("gameobject.duplicate", HandleDuplicateAsync);
        }

        // ── gameobject.create ────────────────────────────────────────────────

        internal static GameObject CreateGameObject(GameObjectCreatePayload request, bool strict = false) => CreateGameObjectCommitted(request, strict, null);
        internal static GameObject CreateGameObjectCommitted(GameObjectCreatePayload request, bool strict, Action guard, Action<GameObject> onCreated = null)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            var parent = request.parentId == 0 ? null : FindByInstanceId(request.parentId);
            if (strict && request.parentId != 0 && parent == null)
                throw new InvalidOperationException($"Parent GameObject not found: {request.parentId}");
            var primitive = PrimitiveType.Cube;
            bool hasPrimitive = !string.IsNullOrEmpty(request.primitiveType)
                && TryParsePrimitiveType(request.primitiveType, out primitive);
            if (strict && !string.IsNullOrEmpty(request.primitiveType) && !hasPrimitive)
                throw new ArgumentException($"Unknown primitive type: {request.primitiveType}", nameof(request));

            var goName = string.IsNullOrEmpty(request.name) ? "New GameObject" : request.name;
            guard?.Invoke(); var go = hasPrimitive ? GameObject.CreatePrimitive(primitive) : new GameObject(goName);
            onCreated?.Invoke(go); guard?.Invoke(); go.name = goName;
            if (parent != null) { guard?.Invoke(); go.transform.SetParent(parent.transform, false); }
            guard?.Invoke(); Undo.RegisterCreatedObjectUndo(go, "Create GameObject");
            guard?.Invoke(); EditorUtility.SetDirty(go);
            return go;
        }

        private async Task HandleCreateAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<GameObjectCreateMessage>(json);
            var p = msg?.payload ?? new GameObjectCreatePayload();
            var tcs = new TaskCompletionSource<GameObjectInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(BuildInfo(CreateGameObject(p)));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                var info = await tcs.Task;
                await _bridge.SendResultAsync(id, "gameobject.create", info, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"创建 GameObject 失败：{ex.Message}", token, "gameobject.create", errorDetail: null, exception: ex);
            }
        }

        // ── gameobject.find ──────────────────────────────────────────────────

        private async Task HandleFindAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<GameObjectFindMessage>(json);
            var p = msg?.payload ?? new GameObjectFindPayload();

            var tcs = new TaskCompletionSource<GameObjectFindResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var result = new GameObjectFindResultPayload { includeHidden = p.includeHidden };

                    // Find by instanceId (exact match, single result)
                    if (p.instanceId != 0)
                    {
                        result.exactInstanceIdLookup = true;
                        var go = FindByInstanceId(p.instanceId);
                        if (go != null)
                            result.gameObjects.Add(BuildInfo(go));
                        result.returnedCount = result.gameObjects.Count;
                        result.matchedAtLeast = result.returnedCount;
                        tcs.TrySetResult(result);
                        return;
                    }

                    Type requiredComponentType = null;
                    if (!string.IsNullOrWhiteSpace(p.componentType))
                    {
                        requiredComponentType = UPilotComponentService.ResolveComponentType(p.componentType);
                        if (requiredComponentType == null)
                            throw new Exception($"Component type not found or ambiguous: {p.componentType}");
                    }

                    int limit = Math.Max(1, Math.Min(p.limit <= 0 ? 100 : p.limit, 1000));
                    var matches = Resources.FindObjectsOfTypeAll<GameObject>()
                        .Where(go => go != null)
                        .Where(go => p.includeHidden || go.hideFlags == HideFlags.None)
                        .Where(go => go.scene.IsValid() && go.scene.isLoaded)
                        .Where(go => p.includeInactive || go.activeInHierarchy)
                        .Where(go => string.IsNullOrEmpty(p.name) || go.name.IndexOf(p.name, StringComparison.OrdinalIgnoreCase) >= 0)
                        .Where(go => string.IsNullOrEmpty(p.tag) || string.Equals(go.tag, p.tag, StringComparison.Ordinal))
                        .Where(go => requiredComponentType == null || go.GetComponent(requiredComponentType) != null)
                        .OrderBy(BuildHierarchyPath, StringComparer.Ordinal)
                        .Take(limit + 1)
                        .ToList();
                    result.truncated = matches.Count > limit;
                    result.matchedAtLeast = matches.Count;
                    foreach (var go in matches.Take(limit))
                        result.gameObjects.Add(BuildInfo(go));
                    result.returnedCount = result.gameObjects.Count;

                    tcs.TrySetResult(result);
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "gameobject.find", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"查找 GameObject 失败：{ex.Message}", token, "gameobject.find", errorDetail: null, exception: ex);
            }
        }

        // ── gameobject.modify ────────────────────────────────────────────────

        internal static GameObjectInfoPayload ModifyGameObject(GameObjectModifyPayload p, bool strict = false) => ModifyGameObjectCommitted(p, strict, null);
        internal static GameObjectInfoPayload ModifyGameObjectCommitted(GameObjectModifyPayload p, bool strict, Action guard)
        {
            if (p == null) throw new ArgumentNullException(nameof(p));
            var go = FindByInstanceId(p.instanceId);
            if (go == null) throw new Exception($"未找到 instanceId={p.instanceId} 的对象");
            if (strict)
            {
                Flow.FlowTargetService.RequireOrdinaryScene(go);
                if (p.activeSelf != -1 || p.parentId != 0)
                    throw new ArgumentException("Strict modification supports only name, tag, layer and isStatic.");
                if (p.name != null && string.IsNullOrWhiteSpace(p.name))
                    throw new ArgumentException("name must not be empty or whitespace.");
                if (p.tag != null && !UnityEditorInternal.InternalEditorUtility.tags.Contains(p.tag))
                    throw new ArgumentException("The requested tag does not exist: " + p.tag);
                if (p.layer < -1 || p.layer > 31 || p.isStatic < -1 || p.isStatic > 1)
                    throw new ArgumentException("layer must be -1 or 0..31; isStatic must be -1, 0 or 1.");
            }

            guard?.Invoke(); Undo.RecordObject(go, "Modify GameObject");
            if (!string.IsNullOrEmpty(p.name)) { guard?.Invoke(); go.name = p.name; }
            if (!string.IsNullOrEmpty(p.tag))
            {
                if (strict) { guard?.Invoke(); go.tag = p.tag; }
                else
                {
                    try { go.tag = p.tag; }
                    catch { /* Preserve the MCP handler's legacy unknown-tag behavior. */ }
                }
            }
            if (p.layer >= 0 && p.layer <= 31) { guard?.Invoke(); go.layer = p.layer; }
            if (p.activeSelf >= 0) go.SetActive(p.activeSelf == 1);
            if (p.isStatic >= 0) { guard?.Invoke(); go.isStatic = p.isStatic == 1; }
            if (p.parentId != 0)
            {
                var newParent = FindByInstanceId(p.parentId);
                if (newParent != null && newParent != go && !newParent.transform.IsChildOf(go.transform))
                    Undo.SetTransformParent(go.transform, newParent.transform, "Reparent GameObject");
            }
            guard?.Invoke(); EditorUtility.SetDirty(go);
            var actual = BuildInfo(go);
            if (strict && ((p.name != null && actual.name != p.name)
                || (p.tag != null && actual.tag != p.tag)
                || (p.layer != -1 && actual.layer != p.layer)
                || (p.isStatic != -1 && actual.isStatic != (p.isStatic == 1))))
                throw new InvalidOperationException("GameObject modification readback did not match the requested fields.");
            return actual;
        }

        private async Task HandleModifyAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<GameObjectModifyMessage>(json);
            var p = msg?.payload ?? new GameObjectModifyPayload();

            if (p.instanceId == 0)
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "instanceId 不能为 0", token, "gameobject.modify");
                return;
            }

            var tcs = new TaskCompletionSource<GameObjectInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(ModifyGameObject(p));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                var info = await tcs.Task;
                await _bridge.SendResultAsync(id, "gameobject.modify", info, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"修改 GameObject 失败：{ex.Message}", token, "gameobject.modify", errorDetail: null, exception: ex);
            }
        }

        // ── gameobject.delete ────────────────────────────────────────────────

        internal static bool MarkSceneDirtyAfterDelete(UnityEngine.SceneManagement.Scene scene, bool isPlaying)
        {
            // PlayMode deletions are runtime-only; MarkSceneDirty throws after the object is already gone.
            if (isPlaying || !scene.IsValid()) return false;
            EditorSceneManager.MarkSceneDirty(scene);
            return scene.isDirty;
        }

        internal static GameObjectDeleteResultPayload DeleteGameObject(ulong instanceId) =>
            DeleteGameObject(instanceId, out _);

        internal static GameObjectDeleteResultPayload DeleteGameObject(ulong instanceId, out bool mutationStarted) => DeleteGameObjectCommitted(instanceId, out mutationStarted, null, null);
        internal static GameObjectDeleteResultPayload DeleteGameObjectCommitted(ulong instanceId, out bool mutationStarted, Action guard, Action continueOwnedMutation)
        {
            mutationStarted = false;
            if (instanceId == 0) throw new ArgumentException("instanceId cannot be zero.", nameof(instanceId));
            var go = FindByInstanceId(instanceId);
            if (go == null) throw new InvalidOperationException($"未找到 instanceId={instanceId} 的对象");
            var scene = go.scene;
            var target = new GameObjectDeleteTargetPayload
            {
                instanceId = instanceId, name = go.name, hierarchyPath = BuildHierarchyPath(go),
                sceneName = scene.IsValid() ? scene.name : string.Empty,
                scenePath = scene.IsValid() ? scene.path : string.Empty,
            };
            guard?.Invoke(); mutationStarted = true;
            Undo.DestroyObjectImmediate(go);
            continueOwnedMutation?.Invoke(); var saveRequired = MarkSceneDirtyAfterDelete(scene, EditorApplication.isPlaying);
            var afterExists = FindByInstanceId(instanceId) != null;
            return new GameObjectDeleteResultPayload
            {
                ok = !afterExists, operation = "delete", target = target,
                beforeExists = true, afterExists = afterExists, businessEffectVerified = !afterExists,
                sceneDirty = scene.IsValid() && scene.isDirty, saveRequired = saveRequired,
                sideEffectsMayHaveOccurred = true,
            };
        }

        private async Task HandleDeleteAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<GameObjectDeleteMessage>(json);
            var p = msg?.payload ?? new GameObjectDeletePayload();

            if (p.instanceId == 0)
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "instanceId 不能为 0", token, "gameobject.delete");
                return;
            }

            var tcs = new TaskCompletionSource<GameObjectDeleteResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            var mutationStarted = false;
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(DeleteGameObject(p.instanceId, out mutationStarted));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                await _bridge.SendResultAsync(id, "gameobject.delete", await tcs.Task, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"删除 GameObject 失败：{ex.Message}", token,
                    "gameobject.delete", new ErrorDetailPayload
                    {
                        commandSubmitted = true,
                        sideEffectsMayHaveOccurred = mutationStarted,
                    }, exception: ex);
            }
        }

        // ── gameobject.move ──────────────────────────────────────────────────

        private async Task HandleMoveAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<GameObjectMoveMessage>(json);
            var p = msg?.payload ?? new GameObjectMovePayload();

            if (p.instanceId == 0)
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "instanceId 不能为 0", token, "gameobject.move");
                return;
            }

            var tcs = new TaskCompletionSource<GameObjectInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var go = FindByInstanceId(p.instanceId);
                    if (go == null)
                    {
                        tcs.TrySetException(new Exception($"未找到 instanceId={p.instanceId} 的对象"));
                        return;
                    }

                    Undo.RecordObject(go.transform, "Move GameObject");

                    if (p.position != null)
                        go.transform.localPosition = new Vector3(p.position.x, p.position.y, p.position.z);

                    if (p.rotation != null)
                        go.transform.localEulerAngles = new Vector3(p.rotation.x, p.rotation.y, p.rotation.z);

                    if (p.scale != null)
                        go.transform.localScale = new Vector3(p.scale.x, p.scale.y, p.scale.z);

                    EditorUtility.SetDirty(go);
                    tcs.TrySetResult(BuildInfo(go));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                var info = await tcs.Task;
                await _bridge.SendResultAsync(id, "gameobject.move", info, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"移动 GameObject 失败：{ex.Message}", token, "gameobject.move", errorDetail: null, exception: ex);
            }
        }

        // ── gameobject.duplicate ────────────────────────────────────────────

        internal static GameObject DuplicateGameObject(ulong instanceId, bool strict = false, Action beforeMutation = null) =>
            DuplicateGameObjectCommitted(instanceId, strict, beforeMutation, null);
        internal static GameObject DuplicateGameObjectCommitted(ulong instanceId, bool strict, Action beforeMutation, Action guard, Action<GameObject> onCreated = null)
        {
            var go = FindByInstanceId(instanceId);
            if (go == null) throw new Exception($"未找到 instanceId={instanceId} 的对象");
            var parent = go.transform.parent;
            var scene = go.scene;
            string name = go.name;
            if (strict)
            {
                Flow.FlowTargetService.RequireOrdinaryScene(go);
                if (parent == null && scene != UnityEngine.SceneManagement.SceneManager.GetActiveScene())
                    throw new InvalidOperationException("Duplicating a root object requires its scene to be active; no scene is switched implicitly.");
            }
            beforeMutation?.Invoke();
            guard?.Invoke(); var clone = UnityEngine.Object.Instantiate(go, parent);
            onCreated?.Invoke(clone); guard?.Invoke(); clone.name = strict ? name : go.name;
            guard?.Invoke(); Undo.RegisterCreatedObjectUndo(clone, "Duplicate GameObject");
            guard?.Invoke(); clone.transform.SetSiblingIndex(go.transform.GetSiblingIndex() + 1);
            guard?.Invoke(); EditorUtility.SetDirty(clone);
            if (strict && (clone == go || clone.name != name || clone.transform.parent != parent || clone.scene != scene))
                throw new InvalidOperationException("Duplicated GameObject identity, name, parent or scene did not match the source.");
            return clone;
        }

        private async Task HandleDuplicateAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<GameObjectDuplicateMessage>(json);
            var p = msg?.payload ?? new GameObjectDuplicatePayload();

            if (p.instanceId == 0)
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "instanceId 不能为 0", token, "gameobject.duplicate");
                return;
            }

            var tcs = new TaskCompletionSource<GameObjectInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(BuildInfo(DuplicateGameObject(p.instanceId)));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                var info = await tcs.Task;
                await _bridge.SendResultAsync(id, "gameobject.duplicate", info, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "INTERNAL_ERROR", $"复制 GameObject 失败：{ex.Message}", token, "gameobject.duplicate", errorDetail: null, exception: ex);
            }
        }

        // ── Helpers ──────────────────────────────────────────────────────────

        public static GameObject FindByInstanceId(ulong instanceId)
        {
            return UPilotEntityIds.GameObjectFromWireId(instanceId);
        }

        public static GameObjectInfoPayload BuildInfo(GameObject go)
        {
            var t = go.transform;
            return new GameObjectInfoPayload
            {
                instanceId = UPilotEntityIds.ToWireId(go),
                name = go.name,
                tag = go.tag,
                layer = go.layer,
                activeSelf = go.activeSelf,
                isStatic = go.isStatic,
                parentId = t.parent != null ? UPilotEntityIds.ToWireId(t.parent.gameObject) : 0,
                hierarchyPath = BuildHierarchyPath(go),
                hideFlags = (int)go.hideFlags,
                hideFlagsName = go.hideFlags.ToString(),
                sceneName = go.scene.name,
                scenePath = go.scene.path,
#if UNITY_6000_4_OR_NEWER
                sceneHandle = go.scene.handle.GetRawData(),
#else
                sceneHandle = unchecked((ulong)(uint)go.scene.handle),
#endif
                componentTypes = go.GetComponents<Component>()
                    .Where(component => component != null)
                    .Select(component => component.GetType().FullName ?? component.GetType().Name)
                    .ToList(),
                transform = new TransformPayload
                {
                    position = new Vec3Payload { x = t.localPosition.x, y = t.localPosition.y, z = t.localPosition.z },
                    rotation = new Vec3Payload { x = t.localEulerAngles.x, y = t.localEulerAngles.y, z = t.localEulerAngles.z },
                    scale = new Vec3Payload { x = t.localScale.x, y = t.localScale.y, z = t.localScale.z },
                },
            };
        }

        private static string BuildHierarchyPath(GameObject go)
        {
            if (go == null) return string.Empty;
            var names = new Stack<string>();
            var current = go.transform;
            while (current != null)
            {
                names.Push(current.name);
                current = current.parent;
            }
            return string.Join("/", names);
        }

        private static bool TryParsePrimitiveType(string value, out PrimitiveType result)
        {
            // Case-insensitive match
            switch (value.ToLowerInvariant())
            {
                case "cube":     result = PrimitiveType.Cube;     return true;
                case "sphere":   result = PrimitiveType.Sphere;   return true;
                case "capsule":  result = PrimitiveType.Capsule;  return true;
                case "cylinder": result = PrimitiveType.Cylinder; return true;
                case "plane":    result = PrimitiveType.Plane;    return true;
                case "quad":     result = PrimitiveType.Quad;     return true;
                default:         result = PrimitiveType.Cube;     return false;
            }
        }
    }
}
