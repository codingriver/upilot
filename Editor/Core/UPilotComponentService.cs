// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // ── M10 Component DTOs ────────────────────────────────────────────────────

    [Serializable]
    public class ComponentAddMessage
    {
        public string id;
        public string type;
        public string name;
        public ComponentAddPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class ComponentAddPayload
    {
        public ulong gameObjectId;
        public string componentType = "";
    }

    [Serializable]
    public class ComponentRemoveMessage
    {
        public string id;
        public string type;
        public string name;
        public ComponentRemovePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class ComponentRemovePayload
    {
        public ulong gameObjectId;
        public string componentType = "";
        public int componentIndex;
    }

    [Serializable]
    public class ComponentTargetPayload
    {
        public ulong gameObjectId;
        public string name;
        public string hierarchyPath;
        public string scenePath;
    }

    [Serializable]
    public class ComponentRemoveResultPayload
    {
        public bool ok;
        public ComponentTargetPayload target;
        public string componentType;
        public int componentIndex;
        public List<ComponentSummaryPayload> beforeComponents = new();
        public List<ComponentSummaryPayload> afterComponents = new();
        public bool sceneDirty;
        public bool requiresSave;
    }

    [Serializable]
    public class ComponentGetMessage
    {
        public string id;
        public string type;
        public string name;
        public ComponentGetPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class ComponentGetPayload
    {
        public ulong gameObjectId;
        public string componentType = "";
        public int componentIndex;
    }

    [Serializable]
    public class ComponentModifyMessage
    {
        public string id;
        public string type;
        public string name;
        public ComponentModifyPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class ComponentModifyPayload
    {
        public ulong gameObjectId;
        public string componentType = "";
        public List<SerializedPropertyWrite> properties = new();
        public int componentIndex;
    }

    [Serializable]
    public class ComponentModifyResultPayload
    {
        public string executionMode;
        public bool runtimeOnly, persisted, readbackVerified;
        public bool ok;
        public int modifiedCount;
        public string componentType;
        public int componentIndex;
        public bool enabled;
        public List<ComponentPropertyPayload> properties = new();
        public List<SerializedPropertyChangePayload> changes = new();
    }

    [Serializable]
    public class ComponentListMessage
    {
        public string id;
        public string type;
        public string name;
        public ComponentListPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class ComponentListPayload
    {
        public ulong gameObjectId;
    }

    [Serializable]
    public class ComponentInfoPayload
    {
        public string componentType;
        public int componentIndex;
        public bool enabled;
        public List<ComponentPropertyPayload> properties = new();
    }

    [Serializable]
    public class ComponentPropertyPayload
    {
        public string name;
        public string propertyPath;
        public string type;
        public string value;
    }

    [Serializable]
    public class ComponentListResultPayload
    {
        public List<ComponentSummaryPayload> components = new();
    }

    [Serializable]
    public class ComponentSummaryPayload
    {
        public string componentType;
        public int componentIndex;
        public bool enabled;
    }

    // ── M10 Component Service ─────────────────────────────────────────────────

    public sealed class UPilotComponentService
    {
        private readonly UPilotBridge _bridge;

        public UPilotComponentService(UPilotBridge bridge)
        {
            _bridge = bridge;
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register("component.add",    HandleComponentAddAsync);
            _bridge.Router.Register("component.remove", HandleComponentRemoveAsync);
            _bridge.Router.Register("component.get",    HandleComponentGetAsync);
            _bridge.Router.Register("component.modify", HandleComponentModifyAsync);
            _bridge.Router.Register("component.list",   HandleComponentListAsync);
        }

        // ── component.add ─────────────────────────────────────────────────────

        internal static Component AddComponent(ComponentAddPayload request, bool strict = false) => AddComponentCommitted(request, strict, null);
        internal static Component AddComponentCommitted(ComponentAddPayload request, bool strict, Action guard)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrEmpty(request.componentType))
                throw new ArgumentException("componentType is required.", nameof(request));
            var go = UPilotGameObjectService.FindByInstanceId(request.gameObjectId);
            if (go == null)
                throw new InvalidOperationException($"未找到指定的 GameObject (ID: {request.gameObjectId})");
            var resolvedType = ResolveComponentType(request.componentType);
            if (resolvedType == null)
                throw new InvalidOperationException($"无法找到组件类型: {request.componentType}");
            HashSet<ulong> beforeIds = null;
            if (strict)
            {
                if (!string.Equals(resolvedType.FullName, request.componentType, StringComparison.Ordinal)
                    || resolvedType.IsAbstract || resolvedType.IsGenericType || resolvedType.ContainsGenericParameters
                    || resolvedType == typeof(Component) || resolvedType == typeof(Behaviour)
                    || resolvedType == typeof(MonoBehaviour) || typeof(Transform).IsAssignableFrom(resolvedType))
                    throw new ArgumentException("An exact, concrete addable component type is required.", nameof(request));
                var existing = go.GetComponents<Component>();
                for (var type = resolvedType; type != null && type != typeof(Component); type = type.BaseType)
                {
                    if (!Attribute.IsDefined(type, typeof(DisallowMultipleComponent), false)) continue;
                    foreach (var item in existing)
                        if (item != null && type.IsInstanceOfType(item))
                            throw new InvalidOperationException($"DisallowMultipleComponent prevents adding another {request.componentType}.");
                }
                beforeIds = new HashSet<ulong>();
                foreach (var item in existing)
                    if (item != null) beforeIds.Add(UPilotEntityIds.ToWireId(item));
            }
            guard?.Invoke(); var component = Undo.AddComponent(go, resolvedType);
            if (component == null)
                throw new InvalidOperationException($"添加组件失败: {request.componentType}");
            if (strict && beforeIds.Contains(UPilotEntityIds.ToWireId(component)))
                throw new InvalidOperationException("AddComponent returned an existing component; no new component identity was acquired.");
            return component;
        }

        private async Task HandleComponentAddAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<ComponentAddMessage>(json);
            var goId = msg?.payload?.gameObjectId ?? 0;
            var typeName = msg?.payload?.componentType ?? "";

            if (string.IsNullOrEmpty(typeName))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "componentType 不能为空", token, "component.add");
                return;
            }

            var tcs = new TaskCompletionSource<ComponentInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var comp = AddComponent(msg.payload);
                    tcs.TrySetResult(BuildComponentInfo(comp, GetComponentIndex(comp.gameObject, comp)));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "component.add", result, token);
                Logger.Log("Component", $"[Component] 添加 {typeName} 到 GameObject({goId})");
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "COMPONENT_ADD_FAILED", ex.Message, token, "component.add", errorDetail: null, exception: ex);
            }
        }

        // ── component.remove ──────────────────────────────────────────────────

        internal static ComponentRemoveResultPayload RemoveComponent(ComponentRemovePayload request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));
            if (string.IsNullOrEmpty(request.componentType))
                throw new ArgumentException("componentType is required.", nameof(request));
            var go = UPilotGameObjectService.FindByInstanceId(request.gameObjectId);
            if (go == null)
                throw new InvalidOperationException($"未找到指定的 GameObject (ID: {request.gameObjectId})");
            var component = FindComponentByTypeAndIndex(go, request.componentType, request.componentIndex);
            if (component == null)
                throw new InvalidOperationException($"组件不存在: {request.componentType}[{request.componentIndex}]");
            var result = RemoveComponent(component);
            result.componentType = request.componentType;
            result.componentIndex = request.componentIndex;
            return result;
        }

        internal static ComponentRemoveResultPayload RemoveComponent(Component component) => RemoveComponentCommitted(component, null, null);
        internal static ComponentRemoveResultPayload RemoveComponentCommitted(Component component, Action guard, Action continueOwnedMutation)
        {
            if (component == null) throw new ArgumentException("Component does not exist.", nameof(component));
            if (component is Transform) throw new InvalidOperationException("Transform 组件无法被移除");
            var go = component.gameObject;
            var scene = go.scene;
            var result = new ComponentRemoveResultPayload
            {
                target = new ComponentTargetPayload
                {
                    gameObjectId = UPilotEntityIds.ToWireId(go), name = go.name,
                    hierarchyPath = BuildHierarchyPath(go.transform),
                    scenePath = scene.IsValid() ? scene.path : "",
                },
                componentType = component.GetType().FullName,
                componentIndex = GetComponentIndex(go, component),
                beforeComponents = BuildComponentSummaries(go),
            };
            guard?.Invoke(); Undo.DestroyObjectImmediate(component);
            if (scene.IsValid()) { continueOwnedMutation?.Invoke(); EditorSceneManager.MarkSceneDirty(scene); }
            result.ok = component == null;
            result.afterComponents = BuildComponentSummaries(go);
            result.sceneDirty = scene.IsValid() && scene.isDirty;
            result.requiresSave = result.sceneDirty;
            if (!result.ok) throw new InvalidOperationException("Component removal could not be verified.");
            return result;
        }

        private async Task HandleComponentRemoveAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<ComponentRemoveMessage>(json);
            var goId = msg?.payload?.gameObjectId ?? 0;
            var typeName = msg?.payload?.componentType ?? "";
            var compIndex = msg?.payload?.componentIndex ?? 0;

            if (string.IsNullOrEmpty(typeName))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "componentType 不能为空", token, "component.remove");
                return;
            }

            var tcs = new TaskCompletionSource<ComponentRemoveResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(RemoveComponent(msg.payload));
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "component.remove", result, token);
                Logger.Log("Component", $"[Component] 移除 {typeName}[{compIndex}] 从 GameObject({goId})");
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "COMPONENT_REMOVE_FAILED", ex.Message, token, "component.remove", errorDetail: null, exception: ex);
            }
        }

        // ── component.get ─────────────────────────────────────────────────────

        private async Task HandleComponentGetAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<ComponentGetMessage>(json);
            var goId = msg?.payload?.gameObjectId ?? 0;
            var typeName = msg?.payload?.componentType ?? "";
            var compIndex = msg?.payload?.componentIndex ?? 0;

            if (string.IsNullOrEmpty(typeName))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "componentType 不能为空", token, "component.get");
                return;
            }

            var tcs = new TaskCompletionSource<ComponentInfoPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var go = UPilotGameObjectService.FindByInstanceId(goId);
                    if (go == null)
                    {
                        tcs.TrySetException(new Exception($"未找到指定的 GameObject (ID: {goId})"));
                        return;
                    }

                    var comp = FindComponentByTypeAndIndex(go, typeName, compIndex);
                    if (comp == null)
                    {
                        tcs.TrySetException(new Exception($"组件不存在: {typeName}[{compIndex}]"));
                        return;
                    }

                    tcs.TrySetResult(BuildComponentInfo(comp, compIndex));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "component.get", result, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "COMPONENT_GET_FAILED", ex.Message, token, "component.get", errorDetail: null, exception: ex);
            }
        }

        // ── component.modify ──────────────────────────────────────────────────

        internal static ComponentModifyResultPayload ModifyProperties(Component comp, int index,
            List<SerializedPropertyWrite> writes, ErrorDetailPayload detail, Action afterCommit = null)
        {
            detail.stage = "validate";
            detail.outcome = "not_executed";
            var state = UStatusService.Current;
            bool runtime = state == UStatus.PlayModeIdle || state == UStatus.PlayModePausedIdle;
            if ((!runtime && state != UStatus.EditModeIdle && state != UStatus.EditModePausedIdle)
                || runtime != EditorApplication.isPlaying || runtime != EditorApplication.isPlayingOrWillChangePlaymode)
                throw new InvalidOperationException("Stable editor mode required: " + state);
            if (runtime && (!Application.IsPlaying(comp.gameObject) || EditorUtility.IsPersistent(comp)
                || !comp.gameObject.scene.IsValid() || !comp.gameObject.scene.isLoaded
                || PrefabStageUtility.GetPrefabStage(comp.gameObject) != null))
                throw new InvalidOperationException("Only a playing scene instance can be modified.");

            using var serialized = new SerializedObject(comp);
            var plan = UPilotSerializedPropertyUtility.Preview(serialized, writes);
            if (plan.modifiedCount == 0)
                throw new InvalidOperationException("No properties were modified; requested values already match the target.");

            var actual = new List<SerializedPropertyChangePayload>();
            bool Observe()
            {
                actual.Clear();
                using var readback = new SerializedObject(comp);
                readback.Update();
                bool matches = true;
                foreach (var expected in plan.changes)
                {
                    var property = readback.FindProperty(expected.propertyPath)
                        ?? throw new InvalidOperationException("Missing after commit: " + expected.propertyPath);
                    var value = UPilotSerializedPropertyUtility.GetDisplayValue(property);
                    matches &= value == expected.newValue;
                    actual.Add(new SerializedPropertyChangePayload {
                        propertyPath = expected.propertyPath, propertyType = expected.propertyType,
                        oldValue = expected.oldValue, newValue = value, modified = value != expected.oldValue });
                }
                detail.stateObserved = true;
                detail.writeCount = actual.FindAll(c => c.modified).Count;
                detail.changed = detail.writeCount != 0;
                detail.changedPaths = actual.FindAll(c => c.modified).ConvertAll(c => c.propertyPath).ToArray();
                detail.outcome = matches ? "applied" : detail.changed ? "partial" : "unknown";
                return matches;
            }

            detail.stage = "commit";
            detail.commandSubmitted = detail.sideEffectsMayHaveOccurred = true;
            detail.outcome = "unknown";
            detail.nextAction = "Read the original component before any further write. Do not replay.";
            try
            {
                if (runtime)
                    UPilotSerializedPropertyUtility.ApplyRuntime(serialized, writes);
                else
                {
                    UPilotSerializedPropertyUtility.Apply(serialized, comp, writes, "Modify Component Properties");
                    detail.stage = "mark_dirty";
                    EditorUtility.SetDirty(comp);
                    if (comp.gameObject.scene.IsValid()) EditorSceneManager.MarkSceneDirty(comp.gameObject.scene);
                }
                detail.stage = "readback";
                afterCommit?.Invoke();
                if (!Observe()) throw new InvalidOperationException("Committed component differs from the requested values.");
                var info = BuildComponentInfo(comp, index);
                return new ComponentModifyResultPayload {
                    ok = true, executionMode = runtime ? "play" : "edit", runtimeOnly = runtime,
                    persisted = false, readbackVerified = true, modifiedCount = detail.writeCount,
                    componentType = info.componentType, componentIndex = info.componentIndex, enabled = info.enabled,
                    properties = info.properties, changes = actual };
            }
            catch
            {
                if (!detail.stateObserved && comp != null)
                {
                    try { Observe(); }
                    catch (Exception readError) { detail.cleanupDiagnostics = new[] { readError.ToString() }; }
                }
                throw;
            }
        }

        private async Task HandleComponentModifyAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<ComponentModifyMessage>(json);
            var goId = msg?.payload?.gameObjectId ?? 0;
            var typeName = msg?.payload?.componentType ?? "";
            var propertyWrites = msg?.payload?.properties ?? new List<SerializedPropertyWrite>();
            var compIndex = msg?.payload?.componentIndex ?? 0;

            if (string.IsNullOrEmpty(typeName))
            {
                await _bridge.SendErrorAsync(id, "INVALID_PAYLOAD", "componentType 不能为空", token, "component.modify");
                return;
            }

            var detail = new ErrorDetailPayload { stage = "resolve", outcome = "not_executed" };
            var tcs = new TaskCompletionSource<ComponentModifyResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var go = UPilotGameObjectService.FindByInstanceId(goId);
                    if (go == null)
                    {
                        tcs.TrySetException(new Exception($"未找到指定的 GameObject (ID: {goId})"));
                        return;
                    }

                    var comp = FindComponentByTypeAndIndex(go, typeName, compIndex);
                    if (comp == null)
                    {
                        tcs.TrySetException(new Exception($"组件不存在: {typeName}[{compIndex}]"));
                        return;
                    }

                    tcs.TrySetResult(ModifyProperties(comp, compIndex, propertyWrites, detail));
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            });

            try
            {
                var result = await tcs.Task;
                await _bridge.SendResultAsync(id, "component.modify", result, token);
                Logger.Log("Component", $"[Component] 修改 {typeName}[{compIndex}] on GameObject({goId})");
            }
            catch (Exception ex)
            {
                detail.exceptionType = ex.GetType().FullName;
                detail.exceptionMessage = ex.Message;
                detail.stackTrace = ex.StackTrace;
                await _bridge.SendErrorAsync(id, "COMPONENT_MODIFY_FAILED", ex.Message, token, "component.modify", detail, ex);
            }
        }

        // ── component.list ────────────────────────────────────────────────────

        private async Task HandleComponentListAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<ComponentListMessage>(json);
            var goId = msg?.payload?.gameObjectId ?? 0;

            var tcs = new TaskCompletionSource<ComponentListResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    var go = UPilotGameObjectService.FindByInstanceId(goId);
                    if (go == null)
                    {
                        tcs.TrySetException(new Exception($"未找到指定的 GameObject (ID: {goId})"));
                        return;
                    }

                    var result = new ComponentListResultPayload();
                    result.components = BuildComponentSummaries(go);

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
                await _bridge.SendResultAsync(id, "component.list", result, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "COMPONENT_LIST_FAILED", ex.Message, token, "component.list", errorDetail: null, exception: ex);
            }
        }

        // ── Helpers ───────────────────────────────────────────────────────────

        /// <summary>Resolve a component type name to System.Type.</summary>
        public static Type ResolveComponentType(string typeName)
        {
            // Try direct lookup in UnityEngine
            var t = Type.GetType($"UnityEngine.{typeName}, UnityEngine");
            if (t != null && typeof(Component).IsAssignableFrom(t)) return t;

            // Try UnityEngine.UI
            t = Type.GetType($"UnityEngine.UI.{typeName}, UnityEngine.UI");
            if (t != null && typeof(Component).IsAssignableFrom(t)) return t;

            // Try UnityEditor
            t = Type.GetType($"UnityEditor.{typeName}, UnityEditor");
            if (t != null && typeof(Component).IsAssignableFrom(t)) return t;

            // Search all loaded assemblies
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                foreach (var asmType in assembly.GetTypes())
                {
                    if ((asmType.Name == typeName || asmType.FullName == typeName)
                        && typeof(Component).IsAssignableFrom(asmType))
                    {
                        return asmType;
                    }
                }
            }

            return null;
        }

        /// <summary>Find a component on a GameObject by type name and index.</summary>
        public static Component FindComponentByTypeAndIndex(GameObject go, string typeName, int index)
        {
            var comps = go.GetComponents<Component>();
            int matchIdx = 0;
            foreach (var c in comps)
            {
                if (c == null) continue;
                if (c.GetType().Name.Equals(typeName, StringComparison.OrdinalIgnoreCase)
                    || c.GetType().FullName == typeName)
                {
                    if (matchIdx == index)
                        return c;
                    matchIdx++;
                }
            }
            return null;
        }

        /// <summary>Get the index of a component among same-type components.</summary>
        private static int GetComponentIndex(GameObject go, Component target)
        {
            var comps = go.GetComponents<Component>();
            int idx = 0;
            var targetType = target.GetType();
            foreach (var c in comps)
            {
                if (c == null) continue;
                if (c == target) return idx;
                if (c.GetType() == targetType) idx++;
            }
            return 0;
        }

        private static List<ComponentSummaryPayload> BuildComponentSummaries(GameObject go)
        {
            var result = new List<ComponentSummaryPayload>();
            var typeCount = new Dictionary<string, int>();
            foreach (var component in go.GetComponents<Component>())
            {
                if (component == null) continue;
                var typeName = component.GetType().Name;
                typeCount.TryGetValue(typeName, out var index);
                typeCount[typeName] = index + 1;
                result.Add(new ComponentSummaryPayload
                {
                    componentType = typeName,
                    componentIndex = index,
                    enabled = IsComponentEnabled(component),
                });
            }
            return result;
        }

        private static string BuildHierarchyPath(Transform transform)
        {
            var names = new List<string>();
            for (var current = transform; current != null; current = current.parent)
                names.Add(current.name);
            names.Reverse();
            return string.Join("/", names);
        }

        /// <summary>Check if a component is enabled (for Behaviours and Renderers).</summary>
        private static bool IsComponentEnabled(Component c)
        {
            if (c is Behaviour b) return b.enabled;
            if (c is Renderer r) return r.enabled;
            if (c is Collider col) return col.enabled;
            return true; // Transform etc. are always "enabled"
        }

        /// <summary>Build a ComponentInfoPayload using SerializedObject.</summary>
        internal static ComponentInfoPayload BuildComponentInfo(Component comp, int index)
        {
            var info = new ComponentInfoPayload
            {
                componentType = comp.GetType().Name,
                componentIndex = index,
                enabled = IsComponentEnabled(comp),
            };

            var so = new SerializedObject(comp);
            var prop = so.GetIterator();
            bool enterChildren = true;
            while (prop.NextVisible(enterChildren))
            {
                enterChildren = false;
                // Skip m_Script field
                if (prop.name == "m_Script") continue;

                info.properties.Add(new ComponentPropertyPayload
                {
                    name = prop.name,
                    propertyPath = prop.propertyPath,
                    type = prop.propertyType.ToString(),
                    value = GetSerializedPropertyValue(prop),
                });
            }

            return info;
        }

        /// <summary>Convert a SerializedProperty value to a string representation.</summary>
        private static string GetSerializedPropertyValue(SerializedProperty prop)
        {
            switch (prop.propertyType)
            {
                case SerializedPropertyType.Integer:       return prop.intValue.ToString();
                case SerializedPropertyType.Boolean:       return prop.boolValue.ToString().ToLower();
                case SerializedPropertyType.Float:         return prop.floatValue.ToString("G");
                case SerializedPropertyType.String:        return prop.stringValue;
                case SerializedPropertyType.Color:
                    return UPilotSerializedPropertyUtility.GetDisplayValue(prop);
                case SerializedPropertyType.ObjectReference:
                    return prop.objectReferenceValue != null ? prop.objectReferenceValue.name : "null";
                case SerializedPropertyType.Enum:          return prop.enumNames[prop.enumValueIndex];
                case SerializedPropertyType.Vector2:
                case SerializedPropertyType.Vector3:
                case SerializedPropertyType.Vector4:
                case SerializedPropertyType.Rect:
                case SerializedPropertyType.Quaternion:
                    return UPilotSerializedPropertyUtility.GetDisplayValue(prop);
                case SerializedPropertyType.LayerMask:     return prop.intValue.ToString();
                case SerializedPropertyType.ArraySize:     return prop.intValue.ToString();
                default:                                   return $"<{prop.propertyType}>";
            }
        }

        // ── Simple JSON parser for flat key-value pairs ───────────────────────

        /// <summary>
        /// Parse a simple flat JSON object like {"key":"value","num":123} into key-value string pairs.
        /// Does NOT handle nested objects as values (they become raw strings).
        /// </summary>
        public static Dictionary<string, string> ParseSimpleJson(string json)
        {
            var result = new Dictionary<string, string>();
            if (string.IsNullOrEmpty(json)) return result;

            // Strip outer braces
            json = json.Trim();
            if (json.StartsWith("{")) json = json.Substring(1);
            if (json.EndsWith("}")) json = json.Substring(0, json.Length - 1);
            json = json.Trim();

            if (string.IsNullOrEmpty(json)) return result;

            int i = 0;
            while (i < json.Length)
            {
                // Skip whitespace and commas
                while (i < json.Length && (json[i] == ' ' || json[i] == ',' || json[i] == '\n' || json[i] == '\r' || json[i] == '\t'))
                    i++;
                if (i >= json.Length) break;

                // Parse key
                var key = ParseJsonString(json, ref i);
                if (key == null) break;

                // Skip colon
                while (i < json.Length && (json[i] == ' ' || json[i] == ':'))
                    i++;
                if (i >= json.Length) break;

                // Parse value
                var val = ParseJsonValue(json, ref i);
                if (val != null)
                    result[key] = val;
            }

            return result;
        }

        private static string ParseJsonString(string json, ref int i)
        {
            if (i >= json.Length || json[i] != '"') return null;
            i++; // skip opening quote
            int start = i;
            while (i < json.Length && json[i] != '"')
            {
                if (json[i] == '\\') i++; // skip escaped char
                i++;
            }
            var str = json.Substring(start, i - start);
            if (i < json.Length) i++; // skip closing quote
            return str;
        }

        private static string ParseJsonValue(string json, ref int i)
        {
            if (i >= json.Length) return null;

            // String value
            if (json[i] == '"')
                return ParseJsonString(json, ref i);

            // Object or array value — capture entire nested structure
            if (json[i] == '{' || json[i] == '[')
            {
                char open = json[i];
                char close = open == '{' ? '}' : ']';
                int depth = 1;
                int start = i;
                i++;
                while (i < json.Length && depth > 0)
                {
                    if (json[i] == open) depth++;
                    else if (json[i] == close) depth--;
                    i++;
                }
                return json.Substring(start, i - start);
            }

            // Number, bool, null
            int valStart = i;
            while (i < json.Length && json[i] != ',' && json[i] != '}' && json[i] != ']'
                   && json[i] != ' ' && json[i] != '\n' && json[i] != '\r')
                i++;
            return json.Substring(valStart, i - valStart);
        }

        // ── Vector/Color parsers ──────────────────────────────────────────────

        private static bool TryParseVec2(string s, out Vector2 v)
        {
            v = Vector2.zero;
            var d = ParseSimpleJson(s);
            if (d.ContainsKey("x") && float.TryParse(d["x"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var x))
                v.x = x;
            if (d.ContainsKey("y") && float.TryParse(d["y"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var y))
                v.y = y;
            return true;
        }

        private static bool TryParseVec3(string s, out Vector3 v)
        {
            v = Vector3.zero;
            var d = ParseSimpleJson(s);
            if (d.ContainsKey("x") && float.TryParse(d["x"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var x))
                v.x = x;
            if (d.ContainsKey("y") && float.TryParse(d["y"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var y))
                v.y = y;
            if (d.ContainsKey("z") && float.TryParse(d["z"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var z))
                v.z = z;
            return true;
        }

        private static bool TryParseVec4(string s, out Vector4 v)
        {
            v = Vector4.zero;
            var d = ParseSimpleJson(s);
            if (d.ContainsKey("x") && float.TryParse(d["x"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var x))
                v.x = x;
            if (d.ContainsKey("y") && float.TryParse(d["y"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var y))
                v.y = y;
            if (d.ContainsKey("z") && float.TryParse(d["z"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var z))
                v.z = z;
            if (d.ContainsKey("w") && float.TryParse(d["w"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var w))
                v.w = w;
            return true;
        }

        private static bool TryParseColor(string s, out Color c)
        {
            c = Color.white;
            var d = ParseSimpleJson(s);
            if (d.ContainsKey("r") && float.TryParse(d["r"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var r))
                c.r = r;
            if (d.ContainsKey("g") && float.TryParse(d["g"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var g))
                c.g = g;
            if (d.ContainsKey("b") && float.TryParse(d["b"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var b))
                c.b = b;
            if (d.ContainsKey("a") && float.TryParse(d["a"], System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var a))
                c.a = a;
            return true;
        }
    }
}
