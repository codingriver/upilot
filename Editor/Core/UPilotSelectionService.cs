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
using UnityEngine;

namespace CodingRiver.UPilot
{
    // ── DTOs ────────────────────────────────────────────────────────────────────

    [Serializable] public class SelectionSetMessage  { public SelectionSetPayload payload; }
    [Serializable]
    public class SelectionSetPayload
    {
        public List<ulong>  gameObjectIds = new();
        public List<string> assetPaths    = new();
    }

    [Serializable]
    public class SelectionResultPayload
    {
        public List<ulong>  selectedGameObjectIds = new();
        public List<string> selectedAssetPaths    = new();
        public ulong        activeGameObjectId;
        public int          selectionCount;
    }

    [Serializable]
    public class SelectionObjectIdentityPayload
    {
        public ulong instanceId;
        public string name;
        public string typeName;
        public string assetPath;
    }

    [Serializable]
    public class SelectionClearResultPayload
    {
        public bool ok;
        public bool businessEffectVerified;
        public bool changed;
        public string status;
        public int beforeSelectionCount;
        public int afterSelectionCount;
        public SelectionObjectIdentityPayload beforeActiveObject;
        public SelectionObjectIdentityPayload afterActiveObject;
    }

    // ── Service ─────────────────────────────────────────────────────────────────

    public class UPilotSelectionService
    {
        private readonly UPilotBridge _bridge;

        public UPilotSelectionService(UPilotBridge bridge) { _bridge = bridge; }

        public void RegisterCommands()
        {
            _bridge.Router.Register("selection.get",   HandleGetAsync);
            _bridge.Router.Register("selection.set",   HandleSetAsync);
            _bridge.Router.Register("selection.clear",  HandleClearAsync);
        }

        // ── selection.get ───────────────────────────────────────────────────────

        private async Task HandleGetAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<SelectionResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try { tcs.SetResult(GetSelection()); }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "selection.get", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SELECTION_GET_FAILED", ex.Message, token, "selection.get", errorDetail: null, exception: ex);
            }
        }

        // ── selection.set ───────────────────────────────────────────────────────

        private async Task HandleSetAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<SelectionSetMessage>(json);
            var p   = msg?.payload ?? new SelectionSetPayload();

            var tcs = new TaskCompletionSource<SelectionResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.SetResult(SetSelection(p));
                }
                catch (Exception ex) { tcs.SetException(ex); }
            });

            try
            {
                var payload = await tcs.Task;
                await _bridge.SendResultAsync(id, "selection.set", payload, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SELECTION_SET_FAILED", ex.Message, token, "selection.set", errorDetail: null, exception: ex);
            }
        }

        // ── selection.clear ─────────────────────────────────────────────────────

        private async Task HandleClearAsync(string id, string json, CancellationToken token)
        {
            var tcs = new TaskCompletionSource<SelectionClearResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try
                {
                    tcs.TrySetResult(ClearSelection());
                }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });

            try
            {
                await _bridge.SendResultAsync(id, "selection.clear", await tcs.Task, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "SELECTION_CLEAR_FAILED", ex.Message, token, "selection.clear",
                    new ErrorDetailPayload { commandSubmitted = true, sideEffectsMayHaveOccurred = true }, exception: ex);
            }
        }

        // ── Helpers ─────────────────────────────────────────────────────────────

        /// <summary>Resolve all requested targets before one write. MCP retains its permissive default.</summary>
        internal static SelectionResultPayload SetSelection(SelectionSetPayload payload, bool requireAll = false)
        {
            if (payload == null) throw new ArgumentNullException(nameof(payload));
            var objects = new List<UnityEngine.Object>();
            foreach (ulong id in payload.gameObjectIds ?? new List<ulong>())
            {
                var value = UPilotEntityIds.GameObjectFromWireId(id);
                if (requireAll && (value == null || UPilotEntityIds.ToWireId(value) != id))
                    throw new InvalidOperationException("Selection GameObject was not found: " + id);
                if (value != null) objects.Add(value);
            }
            foreach (string path in payload.assetPaths ?? new List<string>())
            {
                if (string.IsNullOrEmpty(path))
                {
                    if (requireAll) throw new InvalidOperationException("Selection asset path is empty.");
                    continue;
                }
                var value = AssetDatabase.LoadMainAssetAtPath(path);
                if (requireAll && value == null)
                    throw new InvalidOperationException("Selection asset was not found: " + path);
                if (value != null) objects.Add(value);
            }
            Selection.objects = objects.ToArray();
            if (requireAll && !new HashSet<UnityEngine.Object>(objects).SetEquals(Selection.objects))
                throw new InvalidOperationException("Selection readback did not match all requested objects.");
            return GetSelection();
        }

        [Serializable] internal sealed class StepSelectionIdentity
        {
            public string typeIdentity, guid;
            public ulong wireId;
            public long localFileId;
        }
        [Serializable] internal sealed class PreparedStepSelection
        {
            public bool clear;
            public List<StepSelectionIdentity> targets = new List<StepSelectionIdentity>();
        }
        private static StepSelectionIdentity FreezeStepSelectionIdentity(UnityEngine.Object value)
        {
            if (value == null) throw new InvalidOperationException("STEP_SELECTION_TARGET_MISSING");
            var identity = new StepSelectionIdentity { wireId = UPilotEntityIds.ToWireId(value), typeIdentity = value.GetType().AssemblyQualifiedName, guid = "" };
            if (AssetDatabase.Contains(value))
            {
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out identity.guid, out identity.localFileId))
                    throw new InvalidOperationException("STEP_SELECTION_IDENTITY_UNKNOWN");
            }
            return identity;
        }
        internal static PreparedStepSelection PrepareStepSelection(SelectionSetPayload payload, bool clear = false)
        {
            var result = new PreparedStepSelection { clear = clear };
            if (clear) { result.targets.AddRange(Selection.objects.Select(FreezeStepSelectionIdentity)); return result; }
            foreach (var id in payload.gameObjectIds ?? new List<ulong>())
            {
                var value = UPilotEntityIds.GameObjectFromWireId(id);
                if (value == null || UPilotEntityIds.ToWireId(value) != id) throw new InvalidOperationException("STEP_SELECTION_TARGET_MISSING");
                result.targets.Add(FreezeStepSelectionIdentity(value));
            }
            foreach (var path in payload.assetPaths ?? new List<string>())
                result.targets.Add(FreezeStepSelectionIdentity(AssetDatabase.LoadMainAssetAtPath(path)));
            return result;
        }
        internal static SelectionResultPayload SetPreparedStepSelection(PreparedStepSelection prepared)
        {
            if (prepared == null || prepared.clear) throw new InvalidOperationException("STEP_SELECTION_INTENT_INVALID");
            var objects = prepared.targets.Select(ResolveStepSelectionIdentity).ToArray();
            Selection.objects = objects;
            if (!new HashSet<UnityEngine.Object>(objects).SetEquals(Selection.objects)) throw new InvalidOperationException("STEP_SELECTION_READBACK_MISMATCH");
            return GetSelection();
        }
        internal static SelectionClearResultPayload ClearPreparedStepSelection(PreparedStepSelection prepared)
        {
            if (prepared == null || !prepared.clear) throw new InvalidOperationException("STEP_SELECTION_INTENT_INVALID");
            var original = prepared.targets.Select(ResolveStepSelectionIdentity).ToArray();
            if (!new HashSet<UnityEngine.Object>(original).SetEquals(Selection.objects)) throw new InvalidOperationException("STEP_SELECTION_BASELINE_CHANGED");
            return ClearSelection();
        }
        private static UnityEngine.Object ResolveStepSelectionIdentity(StepSelectionIdentity identity)
        {
            var value = UPilotEntityIds.ObjectFromWireId(identity.wireId);
            if (value == null || UPilotEntityIds.ToWireId(value) != identity.wireId || value.GetType().AssemblyQualifiedName != identity.typeIdentity)
                throw new InvalidOperationException("STEP_SELECTION_TARGET_STALE");
            if (!string.IsNullOrEmpty(identity.guid))
            {
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(value, out string guid, out long fileId)
                    || guid != identity.guid || fileId != identity.localFileId)
                    throw new InvalidOperationException("STEP_SELECTION_TARGET_STALE");
            }
            return value;
        }

        internal static SelectionClearResultPayload ClearSelection()
        {
            var beforeCount = Selection.objects?.Length ?? 0;
            var beforeActive = BuildSelectionIdentity(Selection.activeObject);
            Selection.objects = new UnityEngine.Object[0];
            var afterCount = Selection.objects?.Length ?? 0;
            var afterActive = BuildSelectionIdentity(Selection.activeObject);
            var verified = afterCount == 0 && Selection.activeObject == null;
            return new SelectionClearResultPayload
            {
                ok = verified, businessEffectVerified = verified,
                changed = beforeCount > 0 || beforeActive != null,
                status = beforeCount > 0 || beforeActive != null ? "cleared" : "already_empty",
                beforeSelectionCount = beforeCount, afterSelectionCount = afterCount,
                beforeActiveObject = beforeActive, afterActiveObject = afterActive,
            };
        }

        internal static SelectionResultPayload GetSelection()
        {
            var result = new SelectionResultPayload();

            // Game objects in scene
            foreach (var go in Selection.gameObjects)
            {
                result.selectedGameObjectIds.Add(UPilotEntityIds.ToWireId(go));
            }

            // All selected objects — check for assets
            foreach (var obj in Selection.objects)
            {
                string assetPath = AssetDatabase.GetAssetPath(obj);
                if (!string.IsNullOrEmpty(assetPath))
                {
                    result.selectedAssetPaths.Add(assetPath);
                }
            }

            result.activeGameObjectId = Selection.activeGameObject != null
                ? UPilotEntityIds.ToWireId(Selection.activeGameObject)
                : 0;
            result.selectionCount = Selection.objects.Length;

            return result;
        }

        private static SelectionObjectIdentityPayload BuildSelectionIdentity(UnityEngine.Object value)
        {
            if (value == null) return null;
            return new SelectionObjectIdentityPayload
            {
                instanceId = UPilotEntityIds.ToWireId(value),
                name = value.name,
                typeName = value.GetType().FullName,
                assetPath = AssetDatabase.GetAssetPath(value) ?? string.Empty,
            };
        }
    }
}
