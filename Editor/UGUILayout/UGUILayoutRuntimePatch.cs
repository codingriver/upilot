// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace CodingRiver.UPilot.UGUILayout
{
    [Serializable] public sealed class UGUILayoutRuntimeNode
    {
        public string id, parentId, name, widget, spriteGuid, spriteLocalId;
        public int sibling, fontSize;
        public bool active, raycast;
        public string text;
        public Vector2 anchorMin, anchorMax, pivot, sizeDelta;
        public Vector3 localPosition, localScale;
        public Quaternion localRotation;
        public Color color;
    }
    [Serializable] public sealed class UGUILayoutRuntimePatch
    {
        public string patchId, rootId, status, reason;
        public UGUILayoutRuntimeNode[] baseline = Array.Empty<UGUILayoutRuntimeNode>();
        public UGUILayoutRuntimeNode[] proposed = Array.Empty<UGUILayoutRuntimeNode>();
        public string[] unsupported = Array.Empty<string>();
    }
    public static partial class UGUILayoutRuntime
    {
        private const string PatchKey = "UPilot.UGUILayout.RuntimePatch.v1";
        private static UGUILayoutRuntimePatch runtimePatch;
        [Serializable] private sealed class RuntimeRequestReceipt { public string fingerprint, status; public UGUILayoutRuntimePatch result; }
        public static UGUILayoutRuntimePatch SubmitRuntimePatchRequest(LayoutRequest request, bool capture)
        {
            RequireMain(); if (request == null || !Guid.TryParse(request.requestId, out _) || request.targets == null || request.targets.Length != 1) throw new ArgumentException("UGUI_RUNTIME_REQUEST_INVALID");
            string key = PatchKey + ".receipt." + request.requestId; string fingerprint = Hash((capture ? "capture:" : "baseline:") + JsonUtility.ToJson(request));
            string previous = SessionState.GetString(key, "");
            if (previous != "")
            {
                var receipt = JsonUtility.FromJson<RuntimeRequestReceipt>(previous);
                if (receipt.fingerprint != fingerprint) throw new InvalidOperationException("UGUI_REQUEST_ID_CONFLICT");
                if (receipt.status != "completed") throw new InvalidOperationException("UGUI_RUNTIME_REQUEST_INTERRUPTED: Original request cannot be replayed.");
                return Clone(receipt.result);
            }
            var accepted = new RuntimeRequestReceipt { fingerprint = fingerprint, status = "running" }; SessionState.SetString(key, JsonUtility.ToJson(accepted));
            try { accepted.result = capture ? CaptureRuntimePatch(request.targets[0]) : PrepareRuntimeBaseline(request.targets[0]); accepted.status = "completed"; SessionState.SetString(key, JsonUtility.ToJson(accepted)); return Clone(accepted.result); }
            catch { accepted.status = "failed"; SessionState.SetString(key, JsonUtility.ToJson(accepted)); throw; }
        }
        public static UGUILayoutRuntimePatch RuntimePatchStatus()
        {
            RequireMain(); EnsureRuntimePatch(); return runtimePatch == null ? new UGUILayoutRuntimePatch { status = "none" } : Clone(runtimePatch);
        }
        public static UGUILayoutRuntimePatch PrepareRuntimeBaseline(string rootId)
        {
            Admit(); var root = UGUILayoutIdentity.Rect(rootId); var nodes = root.GetComponentsInChildren<RectTransform>(true);
            if (nodes.Length > 200) throw new InvalidOperationException("UGUI_RUNTIME_TARGET_LIMIT");
            if (nodes.Any(x => UGUILayoutIdentity.Id(x).StartsWith("ugui:", StringComparison.Ordinal))) throw new InvalidOperationException("UGUI_RUNTIME_SAVE_SCENE_FIRST: Baselines require persistent source identities across PlayMode.");
            runtimePatch = new UGUILayoutRuntimePatch { patchId = Guid.NewGuid().ToString("D"), rootId = rootId, status = "baseline", baseline = nodes.Select(RuntimeNode).ToArray() };
            StoreRuntimePatch(); return Clone(runtimePatch);
        }
        public static UGUILayoutRuntimePatch CaptureRuntimePatch(string rootId)
        {
            Admit(true); EnsureRuntimePatch();
            if (!EditorApplication.isPlaying || runtimePatch == null || runtimePatch.rootId != rootId || runtimePatch.baseline.Length == 0) throw new InvalidOperationException("UGUI_RUNTIME_BASELINE_REQUIRED");
            var root = UGUILayoutIdentity.Rect(rootId); var nodes = root.GetComponentsInChildren<RectTransform>(true);
            if (nodes.Length > 200) throw new InvalidOperationException("UGUI_RUNTIME_TARGET_LIMIT");
            var unsupported = new List<string>(); var baselineIds = new HashSet<string>(runtimePatch.baseline.Select(x => x.id));
            var proposed = nodes.Select(RuntimeNode).ToArray();
            foreach (var node in proposed)
                if (!baselineIds.Contains(node.id) && (node.widget == "unsupported" || node.id == rootId)) unsupported.Add(node.id + ": unknown runtime-created component graph");
            runtimePatch.proposed = proposed; runtimePatch.unsupported = unsupported.ToArray(); runtimePatch.status = unsupported.Count == 0 ? "captured" : "unsupported";
            StoreRuntimePatch(); return Clone(runtimePatch);
        }
        private static void ModeChanged(PlayModeStateChange state)
        {
            InvalidatePlans();
            if (state == PlayModeStateChange.ExitingEditMode) { CloseReferenceResources(); StoreRuntimePatch(); }
            if (state == PlayModeStateChange.EnteredEditMode)
            {
                EnsureRuntimePatch(); if (runtimePatch != null && runtimePatch.status == "captured") { runtimePatch.status = "ready_for_review"; StoreRuntimePatch(); }
            }
        }
        private static void EnsureRuntimePatch()
        {
            if (runtimePatch != null) return;
            string json = SessionState.GetString(PatchKey, "");
            if (!string.IsNullOrEmpty(json)) runtimePatch = JsonUtility.FromJson<UGUILayoutRuntimePatch>(json);
        }
        private static void StoreRuntimePatch() { if (runtimePatch != null) SessionState.SetString(PatchKey, JsonUtility.ToJson(runtimePatch)); }
        private static UGUILayoutRuntimeNode RuntimeNode(RectTransform rect)
        {
            var graphic = rect.GetComponent<Graphic>(); var text = rect.GetComponent<Text>(); var image = rect.GetComponent<Image>();
            string guid = "", local = "";
            if (image && image.sprite && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(image.sprite, out string sg, out long si)) { guid = sg; local = si.ToString(System.Globalization.CultureInfo.InvariantCulture); }
            var allowed = new[] { typeof(RectTransform), typeof(CanvasRenderer), typeof(Image), typeof(RawImage), typeof(Text), typeof(Button) };
            string widget = rect.GetComponents<Component>().Any(x => !x || !allowed.Contains(x.GetType())) ? "unsupported" : rect.GetComponent<Button>() ? "button" : image ? "image" : text ? "text" : rect.GetComponent<RawImage>() ? "rawImage" : "empty";
            return new UGUILayoutRuntimeNode { id = UGUILayoutIdentity.Id(rect), parentId = UGUILayoutIdentity.Id(rect.parent), name = rect.name, widget = widget,
                sibling = rect.GetSiblingIndex(), active = rect.gameObject.activeSelf, anchorMin = rect.anchorMin, anchorMax = rect.anchorMax, pivot = rect.pivot, sizeDelta = rect.sizeDelta,
                localPosition = rect.localPosition, localScale = rect.localScale, localRotation = rect.localRotation, color = graphic ? graphic.color : Color.white,
                raycast = graphic && graphic.raycastTarget, text = text ? text.text : "", fontSize = text ? text.fontSize : 0, spriteGuid = guid, spriteLocalId = local };
        }
        private static void PrepareRuntimePatch(Plan plan)
        {
            EnsureRuntimePatch();
            if (runtimePatch == null || runtimePatch.status != "ready_for_review" || runtimePatch.unsupported.Length != 0) throw new InvalidOperationException("UGUI_RUNTIME_PATCH_NOT_READY");
            var patch = Clone(runtimePatch); var root = UGUILayoutIdentity.Rect(patch.rootId);
            var current = root.GetComponentsInChildren<RectTransform>(true).Select(RuntimeNode).ToArray();
            if (JsonUtility.ToJson(new UGUILayoutRuntimePatch { baseline = current }) != JsonUtility.ToJson(new UGUILayoutRuntimePatch { baseline = patch.baseline })) throw new InvalidOperationException("UGUI_RUNTIME_SOURCE_CONFLICT");
            var targets = current.Select(x => UGUILayoutIdentity.Rect(x.id)).ToArray();
            var originalNodes = patch.baseline.ToDictionary(x => x.id);
            var changedNodes = patch.proposed.Where(x => !originalNodes.TryGetValue(x.id, out var original) || JsonUtility.ToJson(x) != JsonUtility.ToJson(original)).ToArray();
            foreach (var node in changedNodes.Where(x => originalNodes.ContainsKey(x.id)))
            {
                var old = originalNodes[node.id]; bool geometry = old.anchorMin != node.anchorMin || old.anchorMax != node.anchorMax || old.pivot != node.pivot || old.sizeDelta != node.sizeDelta || old.localPosition != node.localPosition || old.localRotation != node.localRotation || old.localScale != node.localScale || old.parentId != node.parentId;
                RequireWritable(UGUILayoutIdentity.Rect(node.id), geometry, plan.Request.parameters.persistencePolicy);
            }
            var originalIds = new HashSet<string>(patch.baseline.Select(x => x.id)); var proposalIds = new HashSet<string>(patch.proposed.Select(x => x.id));
            var removed = targets.Where(x => !proposalIds.Contains(UGUILayoutIdentity.Id(x))).ToArray();
            foreach (var target in removed)
            {
                if (target == root || target.GetComponents<Component>().Any(x => !(x is RectTransform) && !(x is CanvasRenderer) && !(x is Graphic))) throw new InvalidOperationException("UGUI_RUNTIME_DELETE_UNKNOWN_BEHAVIOUR");
                RequireNoExternalReferences(target);
            }
            plan.Targets = targets;
            plan.WriteTargets = changedNodes.Where(x => originalNodes.ContainsKey(x.id)).Select(x => UGUILayoutIdentity.Rect(x.id)).Concat(removed).ToArray();
            plan.View.changes = patch.proposed.Select(node => new LayoutChange { targetId = node.id, name = node.name, property = originalIds.Contains(node.id) ? "runtimeFields" : "runtimeCreate", after = JsonUtility.ToJson(node) }).Concat(removed.Select(x => Change(x, "runtimeDelete", x.name, "deleted"))).ToArray();
            var created = new List<RectTransform>();
            Dictionary<string, RectTransform> appliedMap = null;
            var actions = new List<Action> { () =>
            {
                var map = targets.ToDictionary(UGUILayoutIdentity.Id, x => x);
                appliedMap = map;
                foreach (var node in patch.proposed)
                {
                    if (!map.TryGetValue(node.id, out var rect))
                    {
                        if (!map.TryGetValue(node.parentId, out var parent)) throw new InvalidOperationException("UGUI_RUNTIME_PARENT_MAPPING");
                        // Create the node itself; child nodes are carried explicitly by the patch.
                        rect = NewRect(node.name, parent); created.Add(rect); map.Add(node.id, rect);
                        if (node.widget == "image" || node.widget == "button") Undo.AddComponent<Image>(rect.gameObject);
                        if (node.widget == "rawImage") Undo.AddComponent<RawImage>(rect.gameObject);
                        if (node.widget == "text") ConfigureText(Undo.AddComponent<Text>(rect.gameObject), new LayoutParameters());
                        if (node.widget == "button") { var button = Undo.AddComponent<Button>(rect.gameObject); button.targetGraphic = rect.GetComponent<Image>(); }
                    }
                    if (rect != root && map.TryGetValue(node.parentId, out var desiredParent) && rect.parent != desiredParent) Undo.SetTransformParent(rect, desiredParent, "UGUI runtime parent");
                    if (!originalNodes.TryGetValue(node.id, out var original) || JsonUtility.ToJson(node) != JsonUtility.ToJson(original)) ApplyRuntimeNode(rect, node);
                }
                foreach (var node in patch.proposed) map[node.id].SetSiblingIndex(node.sibling);
                foreach (var target in removed.Where(x => !removed.Any(y => y != x && x.IsChildOf(y)))) if (target) Undo.DestroyObjectImmediate(target.gameObject);
            } };
            plan.Execute = () =>
            {
                var result = ExecuteUndo(plan, actions, created, () => {
                    foreach (var node in patch.proposed)
                    {
                        var actual = RuntimeNode(appliedMap[node.id]); actual.id = node.id; actual.parentId = node.parentId;
                        if (JsonUtility.ToJson(actual) != JsonUtility.ToJson(node)) throw new InvalidOperationException("UGUI_RUNTIME_READBACK_FAILED:" + node.id);
                    }
                    if (removed.Any(x => x)) throw new InvalidOperationException("UGUI_RUNTIME_DELETE_READBACK_FAILED");
                });
                if (result.status == "completed") { runtimePatch.status = "applied"; StoreRuntimePatch(); }
                return Task.FromResult(result);
            };
        }
        private static void ApplyRuntimeNode(RectTransform rect, UGUILayoutRuntimeNode node)
        {
            rect.name = node.name; rect.gameObject.SetActive(node.active); rect.anchorMin = node.anchorMin; rect.anchorMax = node.anchorMax; rect.pivot = node.pivot;
            rect.sizeDelta = node.sizeDelta; rect.localPosition = node.localPosition; rect.localRotation = node.localRotation; rect.localScale = node.localScale;
            var graphic = rect.GetComponent<Graphic>(); if (graphic) { graphic.color = node.color; graphic.raycastTarget = node.raycast; }
            var text = rect.GetComponent<Text>(); if (text) { text.text = node.text; text.fontSize = node.fontSize; }
            var image = rect.GetComponent<Image>(); if (image) image.sprite = string.IsNullOrEmpty(node.spriteGuid) ? null : ResolveSprite(new LayoutParameters { assetGuid = node.spriteGuid, localFileId = node.spriteLocalId });
        }
    }
}
