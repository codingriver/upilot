// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.UGUILayout
{
    public static partial class UGUILayoutRuntime
    {
        private static void PrepareEdit(Plan plan)
        {
            var request = plan.Request; var p = request.parameters;
            if (request.targets == null || request.targets.Length == 0 || request.targets.Length > 200 || request.targets.Distinct().Count() != request.targets.Length)
                throw new ArgumentException("UGUI_TARGETS_REQUIRED: 1–200 distinct targets.");
            var targets = request.targets.Select(UGUILayoutIdentity.Rect).ToArray();
            bool nested = targets.Any(x => targets.Any(y => x != y && x.IsChildOf(y)));
            if (nested)
            {
                if (p.nestedSelectionPolicy != "topLevelOnly") throw new InvalidOperationException("UGUI_NESTED_SELECTION");
                var omitted = targets.Where(x => targets.Any(y => x != y && x.IsChildOf(y))).ToArray();
                targets = targets.Except(omitted).ToArray();
                plan.View.warnings = omitted.Select(x => "Excluded descendant: " + UGUILayoutIdentity.Id(x)).ToArray();
            }
            if (targets.Select(x => x.gameObject.scene.handle).Distinct().Count() != 1) throw new InvalidOperationException("UGUI_CROSS_SCENE");
            var canvas = targets[0].GetComponentInParent<Canvas>()?.rootCanvas;
            RectTransform canvasSpace = canvas ? canvas.transform as RectTransform : PrefabStageUtility.GetPrefabStage(targets[0].gameObject)?.prefabContentsRoot.GetComponent<RectTransform>();
            if (!canvasSpace) canvasSpace = Documents.Values.Select(x => UGUILayoutIdentity.Resolve(x.rootId) as RectTransform).FirstOrDefault(root => root && targets.All(x => x == root || x.IsChildOf(root)));
            if (!canvasSpace || targets.Any(x => canvas ? x.GetComponentInParent<Canvas>()?.rootCanvas != canvas : x != canvasSpace && !x.IsChildOf(canvasSpace))) throw new InvalidOperationException("UGUI_COMMON_CANVAS_OR_DOCUMENT_REQUIRED");
            plan.Targets = targets;
            plan.WriteTargets = targets;
            if (request.operation == "copyNames")
            {
                var names = targets.Select(x => p.mode == "names" ? x.name : RelativePath(x, canvasSpace)).ToArray();
                string nameText = p.mode == "json" ? "[" + string.Join(",", names.Select(JsonString)) + "]" : string.Join("\n", names);
                plan.View.message = nameText; plan.Execute = () => Task.FromResult(new LayoutResult { status = "completed", message = nameText }); return;
            }
            if (request.operation == "batchAnalysis")
            {
                var findings = new List<LayoutChange>();
                foreach (var graphic in targets.SelectMany(x => x.GetComponentsInChildren<Graphic>(true)).Distinct())
                    findings.Add(new LayoutChange { targetId = UGUILayoutIdentity.Id(graphic.rectTransform), name = graphic.name, property = "batchCandidate", before = "", after = "texture=" + UGUILayoutIdentity.Id(graphic.mainTexture) + "; material=" + UGUILayoutIdentity.Id(graphic.material) + "; mask=" + (graphic.GetComponentInParent<Mask>() != null) + "; rectMask=" + (graphic.GetComponentInParent<RectMask2D>() != null) });
                plan.View.changes = findings.ToArray(); plan.View.warnings = new[] { "Grouping is a candidate only. Overlap, clipping, material variants and Canvas order may prevent batching. No draw-call measurement was taken." };
                plan.Execute = () => Task.FromResult(new LayoutResult { status = "completed", message = "Read-only candidates; use explicit reorder with an approved permutation." }); return;
            }
            bool geometry = new[] { "align", "distribute", "resize", "move", "group", "ungroup", "siblings", "reorder" }.Contains(request.operation);
            foreach (var target in targets) RequireWritable(target, geometry, p.persistencePolicy);
            if (p.persistencePolicy == "respectStage") plan.View.warnings = plan.View.warnings.Concat(new[] { "Native Prefab Stage Auto Save is respected and may persist edits. Unity Undo does not undo file writes." }).ToArray();
            var mutations = new List<Action>(); var changes = new List<LayoutChange>(); var created = new List<RectTransform>();
            Action verify = () => { };
            if (request.operation == "align" || request.operation == "distribute" || request.operation == "move")
            {
                var space = ResolveSpace(targets, canvasSpace, p);
                var deltas = request.operation == "align" ? UGUILayoutGeometry.Align(targets, space, p) : request.operation == "distribute" ? UGUILayoutGeometry.Distribute(targets, space, p) : targets.ToDictionary(x => x, x => UGUILayoutGeometry.LocalDelta(x, space, new Vector2(p.x, p.y)));
                var expected = deltas.ToDictionary(x => x.Key, x => x.Key.localPosition + x.Value);
                foreach (var pair in expected) { var rect = pair.Key; var value = pair.Value; changes.Add(Change(rect, "localPosition", rect.localPosition, value)); mutations.Add(() => rect.localPosition = value); }
                verify = () => { foreach (var pair in expected) if (Vector3.Distance(pair.Key.localPosition, pair.Value) > UGUILayoutGeometry.Tolerance) throw new InvalidOperationException("UGUI_POSITION_READBACK_FAILED"); };
                plan.Targets = targets.Concat(new[] { space }).Concat(string.IsNullOrEmpty(p.referenceId) ? Array.Empty<RectTransform>() : new[] { UGUILayoutIdentity.Rect(p.referenceId) }).Distinct().ToArray();
            }
            else if (request.operation == "resize")
            {
                if (!new[] { "x", "y", "both" }.Contains(p.axis) || !new[] { "max", "min", "match", "explicit" }.Contains(p.mode)) throw new ArgumentException("UGUI_RESIZE_PARAMETERS");
                var size = p.mode == "max" ? new Vector2(targets.Max(x => x.rect.width), targets.Max(x => x.rect.height)) : p.mode == "min" ? new Vector2(targets.Min(x => x.rect.width), targets.Min(x => x.rect.height)) : p.mode == "match" ? UGUILayoutIdentity.Rect(p.referenceId).rect.size : new Vector2(p.width, p.height);
                if (!UGUILayoutGeometry.Finite(size.x) || !UGUILayoutGeometry.Finite(size.y) || size.x < 0 || size.y < 0) throw new ArgumentException("UGUI_SIZE_INVALID");
                if (!new[] { "pivot", "min", "center", "max" }.Contains(p.resizeAnchor)) throw new ArgumentException("UGUI_RESIZE_ANCHOR_INVALID");
                foreach (var rect in targets)
                {
                    var desired = new Vector2(p.axis == "y" ? rect.rect.width : size.x, p.axis == "x" ? rect.rect.height : size.y);
                    var originalSize = rect.rect.size; var originalPosition = rect.localPosition;
                    var fraction = p.resizeAnchor == "min" ? Vector2.zero : p.resizeAnchor == "max" ? Vector2.one : p.resizeAnchor == "center" ? new Vector2(.5f, .5f) : rect.pivot;
                    var localOffset = Vector2.Scale(originalSize - desired, fraction - rect.pivot);
                    var shift = rect.localRotation * Vector3.Scale(rect.localScale, new Vector3(localOffset.x, localOffset.y, 0));
                    if (Mathf.Abs(shift.z) > .01f) throw new InvalidOperationException("UGUI_RESIZE_DEPTH_CHANGE");
                    changes.Add(Change(rect, "rect.size (preserve " + p.resizeAnchor + ")", rect.rect.size, desired));
                    mutations.Add(() => { rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Horizontal, desired.x); rect.SetSizeWithCurrentAnchors(RectTransform.Axis.Vertical, desired.y); rect.localPosition = originalPosition + shift; });
                }
                verify = () => { foreach (var rect in targets) { if ((p.axis != "y" && Mathf.Abs(rect.rect.width - size.x) > .01f) || (p.axis != "x" && Mathf.Abs(rect.rect.height - size.y) > .01f)) throw new InvalidOperationException("UGUI_SIZE_READBACK_FAILED"); } };
                if (p.mode == "match") plan.Targets = targets.Concat(new[] { UGUILayoutIdentity.Rect(p.referenceId) }).Distinct().ToArray();
            }
            else if (request.operation == "active")
                foreach (var rect in targets) { changes.Add(Change(rect, "activeSelf", rect.gameObject.activeSelf, p.active)); mutations.Add(() => { Undo.RecordObject(rect.gameObject, "UGUI active"); rect.gameObject.SetActive(p.active); }); }
            else if (request.operation == "siblings" || request.operation == "reorder")
            {
                var parent = SameParent(targets); var all = Children(parent).ToList(); var selected = new HashSet<Transform>(targets);
                if (request.operation == "reorder")
                {
                    if (!p.allowReorder || p.order == null || p.order.Length != all.Count || p.order.Distinct().Count() != all.Count) throw new ArgumentException("UGUI_COMPLETE_REORDER_REQUIRED");
                    var desired = p.order.Select(UGUILayoutIdentity.Rect).Cast<Transform>().ToList();
                    if (!new HashSet<Transform>(desired).SetEquals(all)) throw new ArgumentException("UGUI_REORDER_TARGETS_CHANGED"); all = desired;
                    plan.View.warnings = new[] { "Explicit hierarchy reorder may change drawing, raycasts, clipping and batching. It is not a guaranteed optimization." };
                }
                else if (p.direction == "first") all = all.Where(selected.Contains).Concat(all.Where(x => !selected.Contains(x))).ToList();
                else if (p.direction == "last") all = all.Where(x => !selected.Contains(x)).Concat(all.Where(selected.Contains)).ToList();
                else if (p.direction == "previous") { for (int i = 1; i < all.Count; i++) if (selected.Contains(all[i]) && !selected.Contains(all[i - 1])) { var t = all[i - 1]; all[i - 1] = all[i]; all[i] = t; } }
                else if (p.direction == "next") { for (int i = all.Count - 2; i >= 0; i--) if (selected.Contains(all[i]) && !selected.Contains(all[i + 1])) { var t = all[i + 1]; all[i + 1] = all[i]; all[i] = t; } }
                else throw new ArgumentException("UGUI_SIBLING_DIRECTION");
                for (int i = 0; i < all.Count; i++) { var child = all[i]; var index = i; changes.Add(Change(child, "siblingIndex", child.GetSiblingIndex(), index)); mutations.Add(() => child.SetSiblingIndex(index)); }
                plan.Targets = all.OfType<RectTransform>().Concat(new[] { parent }).Distinct().ToArray();
            }
            else if (request.operation == "group")
            {
                var parent = SameParent(targets); var sorted = targets.OrderBy(x => x.GetSiblingIndex()).ToArray();
                if (sorted.Last().GetSiblingIndex() - sorted[0].GetSiblingIndex() != sorted.Length - 1 && !p.allowReorder) throw new InvalidOperationException("UGUI_NONCONTIGUOUS_GROUP");
                var bounds = UGUILayoutGeometry.Union(targets.Select(x => UGUILayoutGeometry.Bounds(x, parent))); var corners = targets.ToDictionary(x => x, Corners);
                changes.Add(new LayoutChange { property = "createGroup", after = string.IsNullOrEmpty(p.name) ? "Container" : p.name });
                mutations.Add(() => {
                    var group = NewRect(string.IsNullOrEmpty(p.name) ? "Container" : p.name, parent); created.Add(group);
                    group.anchorMin = group.anchorMax = parent.pivot; group.pivot = new Vector2(.5f, .5f); group.sizeDelta = bounds.size;
                    group.localPosition = new Vector3(bounds.center.x, bounds.center.y, targets[0].localPosition.z); group.SetSiblingIndex(sorted[0].GetSiblingIndex());
                    foreach (var child in sorted) Undo.SetTransformParent(child, group, "UGUI group");
                });
                verify = () => VerifyCorners(corners); plan.Targets = targets.Concat(new[] { parent }).ToArray();
            }
            else if (request.operation == "ungroup")
            {
                if (targets.Length != 1) throw new ArgumentException("UGUI_ONE_CONTAINER_REQUIRED");
                var group = targets[0]; var parent = group.parent as RectTransform;
                if (!parent || group.childCount == 0 || group.GetComponents<Component>().Any(x => !(x is RectTransform)) || PrefabUtility.IsPartOfPrefabInstance(group)) throw new InvalidOperationException("UGUI_UNGROUP_NOT_PURE_CONTAINER");
                RequireNoExternalReferences(group);
                var children = Children(group).OfType<RectTransform>().ToArray();
                if (children.Length != group.childCount) throw new InvalidOperationException("UGUI_RECT_CHILDREN_REQUIRED");
                foreach (var child in children) { RequireWritable(child, true, p.persistencePolicy); RequireRepresentable(parent.worldToLocalMatrix * child.localToWorldMatrix); }
                var corners = children.ToDictionary(x => x, Corners); int firstIndex = group.GetSiblingIndex();
                changes.Add(Change(group, "ungroup", group.name, string.Join(",", children.Select(x => x.name))));
                mutations.Add(() => { for (int i = 0; i < children.Length; i++) { Undo.SetTransformParent(children[i], parent, "UGUI ungroup"); children[i].SetSiblingIndex(firstIndex + i); } Undo.DestroyObjectImmediate(group.gameObject); });
                verify = () => VerifyCorners(corners); plan.Targets = children.Concat(new[] { group, parent }).ToArray();
            }
            else if (request.operation == "create")
            {
                if (targets.Length != 1) throw new ArgumentException("UGUI_ONE_PARENT_REQUIRED");
                if (!UGUILayoutGeometry.Finite(p.width) || !UGUILayoutGeometry.Finite(p.height) || p.width <= 0 || p.height <= 0 || !UGUILayoutGeometry.Finite(p.x) || !UGUILayoutGeometry.Finite(p.y)) throw new ArgumentException("UGUI_CREATE_SIZE_OR_POSITION");
                if (p.widget == "prefab")
                {
                    var path = AssetPath(p.assetPath, p.assetGuid); var asset = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                    if (!asset || !asset.GetComponent<RectTransform>()) throw new ArgumentException("UGUI_PREFAB_REQUIRED");
                    string dependency = AssetDatabase.GetAssetDependencyHash(path).ToString();
                    plan.Validate = () => { if (!asset || dependency != AssetDatabase.GetAssetDependencyHash(path).ToString()) throw new InvalidOperationException("UGUI_ASSET_CHANGED"); return Task.CompletedTask; };
                    mutations.Add(() => { var instance = (GameObject)PrefabUtility.InstantiatePrefab(asset, targets[0]); Undo.RegisterCreatedObjectUndo(instance, "UGUI prefab"); var rect = (RectTransform)instance.transform; rect.anchoredPosition = new Vector2(p.x, p.y); created.Add(rect); });
                }
                else
                {
                    ValidateWidget(p.widget); Sprite createSprite = null;
                    if (p.widget == "image" && (!string.IsNullOrEmpty(p.assetGuid) || !string.IsNullOrEmpty(p.assetPath)))
                    {
                        createSprite = ResolveSprite(p); if (!createSprite) throw new ArgumentException("UGUI_SPRITE_REQUIRED");
                        string path = AssetDatabase.GetAssetPath(createSprite), hash = AssetDatabase.GetAssetDependencyHash(path).ToString();
                        plan.Validate = () => { if (!createSprite || hash != AssetDatabase.GetAssetDependencyHash(path).ToString()) throw new InvalidOperationException("UGUI_SPRITE_CHANGED"); return Task.CompletedTask; };
                    }
                    mutations.Add(() => { var rect = CreateWidget(targets[0], p); rect.anchoredPosition = new Vector2(p.x, p.y); if (createSprite) { var image = rect.GetComponent<Image>(); image.sprite = createSprite; if (p.nativeSize) image.SetNativeSize(); } created.Add(rect); });
                }
                changes.Add(new LayoutChange { targetId = UGUILayoutIdentity.Id(targets[0]), property = "create", after = p.widget + ":" + p.name });
            }
            else if (request.operation == "component")
            {
                ComponentType(p.component);
                foreach (var rect in targets) { changes.Add(Change(rect, "component", "existing or absent", p.component)); mutations.Add(() => ConfigureComponent(rect, p)); }
            }
            else if (request.operation == "image")
            {
                var sprite = ResolveSprite(p); if (!sprite) throw new ArgumentException("UGUI_SPRITE_REQUIRED");
                foreach (var rect in targets)
                {
                    var image = rect.GetComponent<Image>(); if (!image) throw new ArgumentException("UGUI_IMAGE_COMPONENT_REQUIRED");
                    if (p.nativeSize) RequireWritable(rect, true, p.persistencePolicy);
                    changes.Add(Change(rect, "sprite", image.sprite ? image.sprite.name : "null", sprite.name));
                    mutations.Add(() => { image.sprite = sprite; if (p.nativeSize) image.SetNativeSize(); });
                }
                string assetHash = AssetDatabase.GetAssetDependencyHash(AssetDatabase.GetAssetPath(sprite)).ToString();
                plan.Validate = () => { if (!sprite || assetHash != AssetDatabase.GetAssetDependencyHash(AssetDatabase.GetAssetPath(sprite)).ToString()) throw new InvalidOperationException("UGUI_SPRITE_CHANGED"); return Task.CompletedTask; };
            }
            else throw new ArgumentException("UGUI_OPERATION_UNSUPPORTED");
            plan.View.changes = changes.ToArray();
            plan.Execute = () => Task.FromResult(ExecuteUndo(plan, mutations, created, verify));
        }
        private static LayoutResult ExecuteUndo(Plan plan, List<Action> mutations, List<RectTransform> created, Action verify)
        {
            // No await/yield occurs inside this group: another UI command cannot be included in rollback.
            foreach (var rect in (plan.WriteTargets ?? plan.Targets).Where(x => x)) RequireWritable(rect, false, plan.Request.parameters.persistencePolicy);
            Undo.IncrementCurrentGroup(); int group = Undo.GetCurrentGroup(); Undo.SetCurrentGroupName("UPilot UGUI " + plan.Request.operation);
            var objects = plan.Targets.Where(x => x).SelectMany(x => x.GetComponents<Component>()).Where(x => x).Cast<Object>().Concat(plan.Targets.Where(x => x).Select(x => (Object)x.gameObject)).Distinct().ToArray();
            Undo.RegisterCompleteObjectUndo(objects, "UPilot UGUI " + plan.Request.operation);
            try
            {
                foreach (var action in mutations) action(); verify(); MarkEdited(plan.Targets.Concat(created));
                Undo.CollapseUndoOperations(group);
                var stage = PrefabStageUtility.GetCurrentPrefabStage();
                bool autoSave = stage != null && stage.GetType().GetProperty("autoSave", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic)?.GetValue(stage) is bool value && value;
                return new LayoutResult { status = "completed", edited = "verified", saved = autoSave ? "unverified" : "not_requested", message = autoSave ? "Native Auto Save may persist this edit; asset write completion was not verified by this edit transaction." : "", objects = created.Select(UGUILayoutIdentity.Id).ToArray() };
            }
            catch (Exception error)
            {
                PackageDiagnostics.OperationFailure("UGUILayout", error, plan.Failures); string rollback = "unverified";
                try { Undo.RevertAllDownToGroup(group); rollback = plan.Fingerprint == Fingerprint(plan.Targets) ? "verified" : "unverified"; }
                catch (Exception cleanup)
                {
                    if (plan.Failures == null) PackageDiagnostics.LogException("UGUILayout", cleanup);
                    else plan.Failures.RecordCleanup(cleanup, "UGUI edit rollback");
                }
                return new LayoutResult { status = "failed", edited = "unknown", rollback = rollback, message = error.Message };
            }
        }
        private static RectTransform ResolveSpace(RectTransform[] targets, RectTransform canvas, LayoutParameters p)
        {
            if (p.space == "parent") return SameParent(targets);
            if (p.space == "canvas") return canvas;
            if (p.space == "explicitRect") return UGUILayoutIdentity.Rect(p.spaceId);
            throw new ArgumentException("UGUI_SPACE_INVALID");
        }
        private static RectTransform SameParent(RectTransform[] targets)
        {
            var parent = targets[0].parent as RectTransform;
            if (!parent || targets.Any(x => x.parent != parent)) throw new InvalidOperationException("UGUI_COMMON_RECT_PARENT_REQUIRED");
            return parent;
        }
        private static Transform[] Children(Transform parent) => Enumerable.Range(0, parent.childCount).Select(parent.GetChild).ToArray();
        private static LayoutChange Change(Object target, string property, object before, object after) => new LayoutChange { targetId = UGUILayoutIdentity.Id(target), name = target.name, property = property, before = before?.ToString() ?? "", after = after?.ToString() ?? "" };
        private static string RelativePath(Transform value, Transform root) { var parts = new List<string>(); for (var t = value; t && t != root; t = t.parent) parts.Add(t.name); parts.Reverse(); return string.Join("/", parts); }
        [Serializable] private sealed class StringValue { public string value; }
        private static string JsonString(string value) { var json = JsonUtility.ToJson(new StringValue { value = value }); return json.Substring(9, json.Length - 10); }
        private static Vector3[] Corners(RectTransform rect) { var value = new Vector3[4]; rect.GetWorldCorners(value); return value; }
        private static void VerifyCorners(Dictionary<RectTransform, Vector3[]> originals) { foreach (var pair in originals) { var actual = Corners(pair.Key); for (int i = 0; i < 4; i++) if (Vector3.Distance(pair.Value[i], actual[i]) > .01f) throw new InvalidOperationException("UGUI_GEOMETRY_READBACK_FAILED"); } }
        private static void RequireRepresentable(Matrix4x4 matrix)
        {
            var x = ((Vector3)matrix.GetColumn(0)).normalized; var y = ((Vector3)matrix.GetColumn(1)).normalized; var z = ((Vector3)matrix.GetColumn(2)).normalized;
            if (Mathf.Abs(matrix.determinant) < 1e-8f || Mathf.Abs(Vector3.Dot(x, y)) > 1e-4f || Mathf.Abs(Vector3.Dot(x, z)) > 1e-4f || Mathf.Abs(Vector3.Dot(y, z)) > 1e-4f) throw new InvalidOperationException("UGUI_UNREPRESENTABLE_SHEAR");
        }
        private static void RequireNoExternalReferences(RectTransform group)
        {
            var components = Resources.FindObjectsOfTypeAll<Component>();
            if (components.Length > 20000) throw new InvalidOperationException("UGUI_REFERENCE_SCAN_LIMIT");
            foreach (var component in components)
            {
                if (!component || component is Transform || component.gameObject == group.gameObject || EditorUtility.IsPersistent(component)) continue;
                using (var serialized = new SerializedObject(component))
                {
                    var property = serialized.GetIterator();
                    while (property.Next(true)) if (property.propertyType == SerializedPropertyType.ObjectReference && (property.objectReferenceValue == group || property.objectReferenceValue == group.gameObject))
                        throw new InvalidOperationException("UGUI_CONTAINER_REFERENCED: " + component.name + "." + property.propertyPath);
                }
            }
        }
        private static Sprite ResolveSprite(LayoutParameters p)
        {
            string path = string.IsNullOrEmpty(p.assetGuid) ? p.assetPath : AssetDatabase.GUIDToAssetPath(p.assetGuid);
            var sprites = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().ToArray();
            if (string.IsNullOrEmpty(p.localFileId)) return sprites.Length == 1 ? sprites[0] : null;
            return sprites.FirstOrDefault(x => AssetDatabase.TryGetGUIDAndLocalFileIdentifier(x, out string _, out long id) && id.ToString(System.Globalization.CultureInfo.InvariantCulture) == p.localFileId);
        }
        private static RectTransform NewRect(string name, Transform parent)
        {
            var go = new GameObject(GameObjectUtility.GetUniqueNameForSibling(parent, name), typeof(RectTransform));
            Undo.RegisterCreatedObjectUndo(go, "Create UGUI"); var rect = (RectTransform)go.transform;
            if (parent) Undo.SetTransformParent(rect, parent, "Parent UGUI"); rect.localPosition = Vector3.zero; rect.localRotation = Quaternion.identity; rect.localScale = Vector3.one; return rect;
        }
        private static void ValidateWidget(string widget) { if (!new[] { "empty", "image", "rawImage", "button", "text", "hScroll", "vScroll" }.Contains(widget) && !UGUILayoutAdapters.Supports(widget)) throw new ArgumentException("UGUI_WIDGET_INVALID"); }
        private static RectTransform CreateWidget(RectTransform parent, LayoutParameters p)
        {
            if (UGUILayoutAdapters.Supports(p.widget)) return UGUILayoutAdapters.Create(p.widget, parent, p);
            var root = NewRect(string.IsNullOrEmpty(p.name) ? p.widget : p.name, parent); root.sizeDelta = new Vector2(p.width, p.height);
            if (p.widget == "image" || p.widget == "button") { var img = Undo.AddComponent<Image>(root.gameObject); img.raycastTarget = p.widget == "button" || p.raycastTarget; img.color = p.color; }
            if (p.widget == "rawImage") { var img = Undo.AddComponent<RawImage>(root.gameObject); img.raycastTarget = p.raycastTarget; img.color = p.color; }
            if (p.widget == "text") ConfigureText(Undo.AddComponent<Text>(root.gameObject), p);
            if (p.widget == "button") { var button = Undo.AddComponent<Button>(root.gameObject); button.targetGraphic = root.GetComponent<Image>(); var label = NewRect("Label", root); Stretch(label); ConfigureText(Undo.AddComponent<Text>(label.gameObject), p); }
            if (p.widget == "hScroll" || p.widget == "vScroll")
            {
                var scroll = Undo.AddComponent<ScrollRect>(root.gameObject); scroll.horizontal = p.widget == "hScroll"; scroll.vertical = !scroll.horizontal;
                var viewport = NewRect("Viewport", root); Stretch(viewport); Undo.AddComponent<RectMask2D>(viewport.gameObject);
                var content = NewRect("Content", viewport); Stretch(content); scroll.viewport = viewport; scroll.content = content;
                if (p.includeScrollbars)
                {
                    var bar = NewRect("Scrollbar", root); var image = Undo.AddComponent<Image>(bar.gameObject); var sb = Undo.AddComponent<Scrollbar>(bar.gameObject);
                    sb.targetGraphic = image; var handle = NewRect("Handle", bar); Stretch(handle); Undo.AddComponent<Image>(handle.gameObject); sb.handleRect = handle;
                    if (scroll.horizontal) { bar.anchorMin = Vector2.zero; bar.anchorMax = Vector2.right; bar.sizeDelta = new Vector2(0, 20); scroll.horizontalScrollbar = sb; }
                    else { bar.anchorMin = Vector2.right; bar.anchorMax = Vector2.one; bar.sizeDelta = new Vector2(20, 0); sb.direction = Scrollbar.Direction.BottomToTop; scroll.verticalScrollbar = sb; }
                }
            }
            return root;
        }
        private static void Stretch(RectTransform rect) { rect.anchorMin = Vector2.zero; rect.anchorMax = Vector2.one; rect.offsetMin = rect.offsetMax = Vector2.zero; }
        private static void ConfigureText(Text text, LayoutParameters p)
        {
            text.text = p.text; text.color = p.color; text.alignment = TextAnchor.MiddleCenter; text.raycastTarget = p.raycastTarget;
#if UNITY_2022_2_OR_NEWER
            text.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
#else
            text.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
#endif
        }
        private static Type ComponentType(string name) => name == "image" ? typeof(Image) : name == "horizontalLayout" ? typeof(HorizontalLayoutGroup) : name == "verticalLayout" ? typeof(VerticalLayoutGroup) : name == "gridLayout" ? typeof(GridLayoutGroup) : throw new ArgumentException("UGUI_COMPONENT_INVALID");
        private static void ConfigureComponent(RectTransform rect, LayoutParameters p)
        {
            var type = ComponentType(p.component);
            var component = rect.GetComponent(type);
            if (!component) component = Undo.AddComponent(rect.gameObject, type);
            if (!component) throw new InvalidOperationException("UGUI_COMPONENT_CREATION_FAILED: " + type.FullName);
            if (component is Image image) { image.raycastTarget = p.raycastTarget; image.color = p.color; }
            if (component is HorizontalOrVerticalLayoutGroup layout) { layout.spacing = p.spacing; layout.childControlWidth = layout.childControlHeight = false; layout.childForceExpandWidth = layout.childForceExpandHeight = false; }
            if (component is GridLayoutGroup grid) { grid.cellSize = new Vector2(p.width, p.height); grid.spacing = new Vector2(p.spacing, p.spacing); }
        }
    }
}
