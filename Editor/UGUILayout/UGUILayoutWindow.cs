// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.UGUILayout
{
    public sealed partial class UGUILayoutWindow : EditorWindow
    {
        private int tab;
        private Vector2 scroll;
        private string operation = "align", message = "", documentId = "", folder = "Assets";
        private LayoutParameters parameters = new LayoutParameters();
        private LayoutPlanView preview;
        private bool waiting, sceneTools;
        private GameObject template;
        private Sprite sprite;
        private string captureId;
        private LayoutDocument[] library = Array.Empty<LayoutDocument>();
        private int libraryPage;
        private double lastNudge;
        private int nudgeGroup = -1;
        private string nudgeContext;
        private Material referenceMaterial;
        private Mesh referenceQuad;
        [MenuItem("UPilot/UGUI Layout", false, 106)]
        public static void Open() => GetWindow<UGUILayoutWindow>("UGUI Layout");
        private void OnEnable() { SceneView.duringSceneGui += SceneGui; }
        private void OnDisable()
        {
            SceneView.duringSceneGui -= SceneGui;
            if (referenceMaterial) DestroyImmediate(referenceMaterial);
            if (referenceQuad) DestroyImmediate(referenceQuad);
        }
        private void OnGUI()
        {
            var catalog = UGUILayoutRuntime.Catalog();
            if (!catalog.enabled) { EditorGUILayout.HelpBox("Enable UGUI Layout in UPilot's Plugins page and save settings.", MessageType.Info); return; }
            tab = GUILayout.Toolbar(tab, new[] { "Layout", "Documents", "References", "PlayMode", "PNG" });
            scroll = EditorGUILayout.BeginScrollView(scroll);
            using (new EditorGUI.DisabledScope(waiting || (UGUILayoutRuntime.Busy && tab != 4)))
            {
                if (tab == 0) DrawLayout(); else if (tab == 1) DrawDocuments(); else if (tab == 2) DrawReferences(); else if (tab == 3) DrawRuntime(); else DrawCapture();
            }
            if (preview != null)
            {
                EditorGUILayout.Space(); EditorGUILayout.LabelField("Change preview", EditorStyles.boldLabel);
                foreach (var warning in preview.warnings) EditorGUILayout.HelpBox(warning, MessageType.Warning);
                foreach (var change in preview.changes.Take(200)) EditorGUILayout.LabelField(change.name + " / " + change.property, change.before + " → " + change.after, EditorStyles.wordWrappedLabel);
                if (!string.IsNullOrEmpty(preview.message)) EditorGUILayout.SelectableLabel(preview.message, GUILayout.Height(70));
                using (new EditorGUI.DisabledScope(waiting || UGUILayoutRuntime.Busy))
                    if (GUILayout.Button("Apply this preview")) Run(async () => { var result = await UGUILayoutRuntime.ApplyAsync(new LayoutApplyRequest { requestId = Guid.NewGuid().ToString("D"), planId = preview.planId, token = preview.token }); message = result.status + ": " + result.message; preview = null; });
            }
            if (!string.IsNullOrEmpty(message)) EditorGUILayout.HelpBox(message, MessageType.Info);
            EditorGUILayout.EndScrollView();
        }
        private RectTransform[] Selected => Selection.gameObjects.Select(x => x.GetComponent<RectTransform>()).Where(x => x).ToArray();
        private void DrawLayout()
        {
            var actions = new[] { "align", "distribute", "resize", "move", "siblings", "active", "group", "ungroup", "create", "component", "image", "copyNames", "batchAnalysis", "reorder" };
            int selected = Array.IndexOf(actions, operation); operation = actions[EditorGUILayout.Popup("Operation", Mathf.Max(0, selected), actions)];
            EditorGUILayout.LabelField("Selected RectTransforms", Selected.Length.ToString());
            DrawRelatedTools();
            parameters.persistencePolicy = Choice("Persistence", parameters.persistencePolicy, "editOnly", "respectStage");
            parameters.nestedSelectionPolicy = Choice("Nested selection", parameters.nestedSelectionPolicy, "reject", "topLevelOnly");
            if (operation == "align" || operation == "distribute" || operation == "move")
            {
                parameters.space = Choice("Reference space", parameters.space, "parent", "canvas", "explicitRect");
                if (parameters.space == "explicitRect") parameters.spaceId = TargetField("Space Rect", parameters.spaceId);
                parameters.axis = Choice("Axis", parameters.axis, "x", "y");
            }
            if (operation == "align")
            {
                parameters.edge = Choice("Edge", parameters.edge, "min", "center", "max"); parameters.reference = Choice("Reference", parameters.reference, "selectionBounds", "activeTarget", "explicitRect");
                if (parameters.reference != "selectionBounds") parameters.referenceId = TargetField("Reference Rect", parameters.referenceId);
            }
            if (operation == "distribute") { parameters.mode = Choice("Distribution", parameters.mode, "centers", "gaps", "fixedGap"); parameters.gap = EditorGUILayout.FloatField("Gap", parameters.gap); parameters.allowOverlap = EditorGUILayout.Toggle("Allow negative gaps", parameters.allowOverlap); }
            if (operation == "resize") { parameters.axis = Choice("Dimensions", parameters.axis, "x", "y", "both"); parameters.mode = Choice("Local rectangle size", parameters.mode, "max", "min", "match", "explicit"); parameters.resizeAnchor = Choice("Preserve", parameters.resizeAnchor, "pivot", "min", "center", "max"); SizeFields(); if (parameters.mode == "match") parameters.referenceId = TargetField("Match Rect", parameters.referenceId); }
            if (operation == "move") { parameters.x = EditorGUILayout.FloatField("X offset", parameters.x); parameters.y = EditorGUILayout.FloatField("Y offset", parameters.y); }
            if (operation == "siblings") parameters.direction = Choice("Sibling order", parameters.direction, "first", "last", "previous", "next");
            if (operation == "active") parameters.active = EditorGUILayout.Toggle("Active self", parameters.active);
            if (operation == "group") { parameters.name = EditorGUILayout.TextField("Container name", parameters.name); parameters.allowReorder = EditorGUILayout.Toggle("Allow drawing order changes", parameters.allowReorder); }
            if (operation == "create")
            {
                parameters.widget = Choice("Widget", parameters.widget, UGUILayoutRuntime.Catalog().widgets); parameters.name = EditorGUILayout.TextField("Name", parameters.name); SizeFields();
                parameters.text = EditorGUILayout.TextField("Label", parameters.text); parameters.color = EditorGUILayout.ColorField("Color", parameters.color); parameters.raycastTarget = EditorGUILayout.Toggle("Raycast target", parameters.raycastTarget); parameters.includeScrollbars = EditorGUILayout.Toggle("Scrollbars", parameters.includeScrollbars);
                if (parameters.widget == "prefab") { template = (GameObject)EditorGUILayout.ObjectField("Prefab", template, typeof(GameObject), false); parameters.assetPath = template ? AssetDatabase.GetAssetPath(template) : ""; parameters.assetGuid = ""; }
            }
            if (operation == "component") { parameters.component = Choice("Component", parameters.component, "image", "horizontalLayout", "verticalLayout", "gridLayout"); SizeFields(); parameters.spacing = EditorGUILayout.FloatField("Spacing", parameters.spacing); parameters.color = EditorGUILayout.ColorField("Color", parameters.color); parameters.raycastTarget = EditorGUILayout.Toggle("Raycast target", parameters.raycastTarget); }
            if (operation == "image") { sprite = (Sprite)EditorGUILayout.ObjectField("Sprite", sprite, typeof(Sprite), false); parameters.nativeSize = EditorGUILayout.Toggle("Native size", parameters.nativeSize); if (sprite && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sprite, out string guid, out long id)) { parameters.assetGuid = guid; parameters.localFileId = id.ToString(); } }
            if (operation == "copyNames") parameters.mode = Choice("Format", parameters.mode, "paths", "names", "json");
            if (operation == "reorder")
            {
                EditorGUILayout.HelpBox("Select one parent. Explicitly edit the full child order below; every child must appear once. No automatic batching reorder is performed.", MessageType.Warning);
                if (GUILayout.Button("Read current child order") && Selected.Length == 1) parameters.order = Enumerable.Range(0, Selected[0].childCount).Select(i => UGUILayoutIdentity.Id(Selected[0].GetChild(i))).ToArray();
                for (int i = 0; i < parameters.order.Length; i++)
                {
                    EditorGUILayout.BeginHorizontal(); var obj = UGUILayoutIdentity.Resolve(parameters.order[i]); EditorGUILayout.LabelField(obj ? obj.name : "Missing");
                    if (i > 0 && GUILayout.Button("↑", GUILayout.Width(30))) { var temp = parameters.order[i - 1]; parameters.order[i - 1] = parameters.order[i]; parameters.order[i] = temp; }
                    EditorGUILayout.EndHorizontal();
                }
                parameters.allowReorder = EditorGUILayout.Toggle("Accept possible visual changes", parameters.allowReorder);
            }
            sceneTools = EditorGUILayout.Toggle("Scene shortcuts / context menu", sceneTools);
            if (GUILayout.Button("Preview")) RequestPreview(operation);
            if (operation == "copyNames" && preview != null && GUILayout.Button("Copy preview text")) GUIUtility.systemCopyBuffer = preview.message;
        }
        private void DrawDocuments()
        {
            if (GUILayout.Button("Attach selected Canvas / layout") && Selected.Length == 1) { documentId = UGUILayoutRuntime.AttachDocument(Selected[0]).documentId; message = "Attached editing document."; }
            foreach (var doc in UGUILayoutRuntime.QueryDocuments().documents)
            {
                EditorGUILayout.BeginHorizontal(); if (GUILayout.Toggle(documentId == doc.documentId, string.IsNullOrEmpty(doc.assetPath) ? "Unsaved document" : doc.assetPath, "Button")) documentId = doc.documentId;
                if (GUILayout.Button("Select", GUILayout.Width(60))) { var value = UGUILayoutIdentity.Resolve(doc.rootId); if (value) Selection.activeObject = value; }
                EditorGUILayout.EndHorizontal();
            }
            parameters.documentId = documentId; template = (GameObject)EditorGUILayout.ObjectField("Prefab / template", template, typeof(GameObject), false);
            parameters.assetPath = template ? AssetDatabase.GetAssetPath(template) : EditorGUILayout.TextField("Asset path", parameters.assetPath);
            parameters.assetGuid = ""; parameters.name = EditorGUILayout.TextField("New document name", parameters.name); SizeFields();
            parameters.persistencePolicy = Choice("Persistence", parameters.persistencePolicy, "editOnly", "respectStage");
            parameters.saveMode = Choice("Save as", parameters.saveMode, "prefab", "variant"); parameters.overwrite = EditorGUILayout.Toggle("Overwrite existing target", parameters.overwrite);
            parameters.unsavedPolicy = Choice("Dirty Stage when switching", parameters.unsavedPolicy, "cancel", "save", "discard");
            foreach (var action in new[] { "create", "open", "reload", "save", "saveAs", "close", "arrange" }) if (GUILayout.Button("Preview " + action)) RequestPreview("document." + action);
            folder = EditorGUILayout.TextField("Prefab library folder", folder);
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Refresh library")) { libraryPage = 0; ReadLibrary(); }
            if (GUILayout.Button("Previous") && libraryPage > 0) { libraryPage--; ReadLibrary(); }
            if (GUILayout.Button("Next") && library.Length == 100) { libraryPage++; ReadLibrary(); }
            EditorGUILayout.EndHorizontal();
            foreach (var item in library)
                if (GUILayout.Button(item.assetPath)) { parameters.assetPath = item.assetPath; template = AssetDatabase.LoadAssetAtPath<GameObject>(item.assetPath); RequestPreview("document.open"); }
        }
        private void ReadLibrary() { try { library = UGUILayoutRuntime.QueryDocuments(folder, libraryPage * 100, 100).documents; } catch (Exception ex) { Report(ex); } }
        private void DrawReferences()
        {
            parameters.documentId = documentId;
            if (string.IsNullOrEmpty(documentId)) { EditorGUILayout.HelpBox("Attach or open a document first.", MessageType.Info); return; }
            foreach (var reference in UGUILayoutRuntime.QueryReferences(documentId).references)
            {
                if (GUILayout.Button(reference.source)) { parameters.referenceImageId = reference.id; parameters.name = reference.label; parameters.mode = "manual"; parameters.x = reference.x; parameters.y = reference.y; parameters.width = reference.width; parameters.height = reference.height; parameters.opacity = reference.opacity; parameters.rotation = reference.rotation; parameters.locked = reference.locked; parameters.visible = reference.visible; }
                EditorGUILayout.LabelField("Source pixels", reference.pixelWidth + " × " + reference.pixelHeight);
                var texture = UGUILayoutRuntime.ReferenceTextureFor(reference.id);
                if (texture && reference.visible)
                {
                    var area = GUILayoutUtility.GetRect(200, 160); var previousColor = GUI.color; var matrix = GUI.matrix;
                    try { GUI.color = new Color(1, 1, 1, reference.opacity); GUIUtility.RotateAroundPivot(reference.rotation, area.center); GUI.DrawTexture(area, texture, ScaleMode.ScaleToFit, true); }
                    finally { GUI.color = previousColor; GUI.matrix = matrix; }
                }
                else if (GUILayout.Button("Load reference preview")) Run(() => UGUILayoutRuntime.LoadReferenceTextureAsync(documentId, reference.id));
            }
            if (GUILayout.Button("Choose reference image")) { var file = EditorUtility.OpenFilePanel("Reference image", "", "png,jpg,jpeg"); if (!string.IsNullOrEmpty(file)) parameters.assetPath = file; }
            EditorGUILayout.LabelField("Image", parameters.assetPath); parameters.name = EditorGUILayout.TextField("Label", parameters.name); parameters.x = EditorGUILayout.FloatField("X", parameters.x); parameters.y = EditorGUILayout.FloatField("Y", parameters.y); SizeFields();
            parameters.opacity = EditorGUILayout.Slider("Opacity", parameters.opacity, 0, 1); parameters.rotation = EditorGUILayout.FloatField("Rotation", parameters.rotation);
            parameters.nativeSize = EditorGUILayout.Toggle("Use original pixel size", parameters.nativeSize); parameters.visible = EditorGUILayout.Toggle("Visible", parameters.visible); parameters.locked = EditorGUILayout.Toggle("Locked", parameters.locked);
            foreach (var action in new[] { "add", "update", "remove" }) if (GUILayout.Button("Preview reference " + action)) { parameters.mode = "manual"; RequestPreview("reference." + action); }
            if (GUILayout.Button("Preview fit selected reference to document")) { parameters.mode = "fit"; RequestPreview("reference.update"); }
            if (GUILayout.Button("Preview move reference to front")) { parameters.mode = "reorder"; parameters.direction = "last"; RequestPreview("reference.update"); }
            if (GUILayout.Button("Preview move reference to back")) { parameters.mode = "reorder"; parameters.direction = "first"; RequestPreview("reference.update"); }
            if (GUILayout.Button("Import selected reference as UI Image"))
            {
                var selected = UGUILayoutRuntime.QueryReferences(documentId).references.FirstOrDefault(x => x.id == parameters.referenceImageId);
                if (selected != null) { string path = EditorUtility.SaveFilePanelInProject("Import reference Sprite", "Reference", System.IO.Path.GetExtension(selected.source).TrimStart('.'), "Choose a project Sprite asset path."); if (path != "") { parameters.assetPath = path; RequestPreview("reference.import"); } }
            }
        }
        private void DrawRuntime()
        {
            EditorGUILayout.HelpBox("Record a baseline before PlayMode. Capture supported layout changes while playing, then review and apply after returning to EditMode. No mode is switched automatically.", MessageType.Info);
            var state = UGUILayoutRuntime.RuntimePatchStatus(); EditorGUILayout.LabelField("Patch", state.status);
            if (GUILayout.Button("Record baseline from selected root") && Selected.Length == 1) { try { state = UGUILayoutRuntime.PrepareRuntimeBaseline(UGUILayoutIdentity.Id(Selected[0])); message = state.status; } catch (Exception ex) { Report(ex); } }
            if (GUILayout.Button("Capture changes from recorded root")) { try { state = UGUILayoutRuntime.CaptureRuntimePatch(state.rootId); message = state.status + string.Join("\n", state.unsupported); } catch (Exception ex) { Report(ex); } }
            if (GUILayout.Button("Preview captured patch")) RequestPreview("runtime.apply");
        }
        private void DrawCapture()
        {
            parameters.pixelWidth = EditorGUILayout.IntField("Width", parameters.pixelWidth); parameters.pixelHeight = EditorGUILayout.IntField("Height", parameters.pixelHeight);
            if (GUILayout.Button("Choose PNG path")) parameters.outputPath = EditorUtility.SaveFilePanel("UGUI preview PNG", "", "ugui-preview", "png");
            EditorGUILayout.LabelField("Output", parameters.outputPath);
            if (GUILayout.Button("Capture selected layout"))
            {
                try { var request = Request("capture"); captureId = request.requestId; message = UGUILayoutRuntime.StartCapture(request).status; }
                catch (Exception ex) { Report(ex); }
            }
            if (!string.IsNullOrEmpty(captureId)) { var result = UGUILayoutRuntime.CaptureStatus(captureId); EditorGUILayout.LabelField(result.status + " / cleanup " + result.cleanup); if (GUILayout.Button("Cancel original capture")) UGUILayoutRuntime.CancelCapture(captureId); foreach (var path in result.paths) EditorGUILayout.SelectableLabel(path, GUILayout.Height(20)); }
        }
        private void SizeFields() { parameters.width = EditorGUILayout.FloatField("Width (local UI units)", parameters.width); parameters.height = EditorGUILayout.FloatField("Height (local UI units)", parameters.height); }
        private static string Choice(string label, string current, params string[] values) => values[EditorGUILayout.Popup(label, Mathf.Max(0, Array.IndexOf(values, current)), values)];
        private static string TargetField(string label, string id) { var obj = UGUILayoutIdentity.Resolve(id); var rect = (RectTransform)EditorGUILayout.ObjectField(label, obj, typeof(RectTransform), true); return rect ? UGUILayoutIdentity.Id(rect) : ""; }
        private LayoutRequest Request(string action)
        {
            var targets = Selected;
            if (action == "reorder" && targets.Length == 1) targets = Enumerable.Range(0, targets[0].childCount).Select(i => targets[0].GetChild(i)).OfType<RectTransform>().ToArray();
            return new LayoutRequest { requestId = Guid.NewGuid().ToString("D"), operation = action, targets = targets.Select(UGUILayoutIdentity.Id).ToArray(), parameters = UGUILayoutRuntime.Clone(parameters) };
        }
        private void RequestPreview(string action)
        {
            if (action == "document.create" && template) parameters.assetGuid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(template));
            var request = Request(action); Run(async () => { preview = await UGUILayoutRuntime.PreviewAsync(request); message = "Preview is bound to these objects and their current state."; });
        }
        private void Run(Func<Task> action) { if (waiting) return; waiting = true; _ = Observe(); async Task Observe() { try { await action(); } catch (Exception ex) { Report(ex); } finally { waiting = false; if (this) Repaint(); } } }
        private void Report(Exception error) { PackageDiagnostics.LogException("UGUILayout", error); message = error.Message; }
        private void SceneGui(SceneView scene)
        {
            DrawSceneReferences();
            if (!sceneTools || !UGUILayoutRuntime.Enabled || UGUILayoutRuntime.Busy || waiting || EditorApplication.isPlaying) return;
            var e = Event.current;
            if ((e.type == EventType.DragUpdated || e.type == EventType.DragPerform) && Selected.Length == 1 && DragAndDrop.objectReferences.Length == 1)
            {
                var dragged = DragAndDrop.objectReferences[0]; var prefab = dragged as GameObject; var image = dragged as Sprite;
                if (image || prefab && EditorUtility.IsPersistent(prefab) && prefab.GetComponent<RectTransform>())
                {
                    DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
                    if (e.type == EventType.DragPerform)
                    {
                        var parent = Selected[0]; var ray = HandleUtility.GUIPointToWorldRay(e.mousePosition); var plane = new Plane(parent.forward, parent.position);
                        if (plane.Raycast(ray, out float distance))
                        {
                            var position = parent.InverseTransformPoint(ray.GetPoint(distance)); parameters.x = position.x; parameters.y = position.y;
                            parameters.widget = image ? "image" : "prefab"; parameters.name = dragged.name; parameters.assetPath = AssetDatabase.GetAssetPath(dragged);
                            if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(dragged, out string guid, out long local)) { parameters.assetGuid = guid; parameters.localFileId = local.ToString(); }
                            DragAndDrop.AcceptDrag(); RequestPreview("create");
                        }
                    }
                    e.Use();
                }
            }
            if (e.type == EventType.ContextClick && Selected.Length > 0)
            {
                var menu = new GenericMenu(); foreach (var action in new[] { "align", "distribute", "resize", "group", "ungroup", "active", "copyNames" }) { var selectedAction = action; menu.AddItem(new GUIContent("UGUI/Preview " + action), false, () => { operation = selectedAction; RequestPreview(selectedAction); }); } menu.ShowAsContext(); e.Use();
            }
            if (e.type == EventType.KeyDown && GUIUtility.keyboardControl == 0 && !EditorGUIUtility.editingTextField && Selected.Length > 0)
            {
                Vector2 delta = e.keyCode == KeyCode.LeftArrow ? Vector2.left : e.keyCode == KeyCode.RightArrow ? Vector2.right : e.keyCode == KeyCode.UpArrow ? Vector2.up : e.keyCode == KeyCode.DownArrow ? Vector2.down : Vector2.zero;
                if (delta != Vector2.zero && focusedWindow == scene)
                {
                    parameters.x = delta.x * (e.shift ? 10 : 1); parameters.y = delta.y * (e.shift ? 10 : 1); parameters.space = "parent";
                    var request = Request("move"); string context = string.Join("|", request.targets); int previousGroup = Undo.GetCurrentGroup();
                    bool merge = context == nudgeContext && EditorApplication.timeSinceStartup - lastNudge < .6 && previousGroup == nudgeGroup;
                    Run(async () => { var plan = await UGUILayoutRuntime.PreviewAsync(request); var result = await UGUILayoutRuntime.ApplyAsync(new LayoutApplyRequest { requestId = Guid.NewGuid().ToString("D"), planId = plan.planId, token = plan.token });
                        if (result.status != "completed") throw new InvalidOperationException(result.message);
                        int currentGroup = Undo.GetCurrentGroup(); if (merge && currentGroup == previousGroup + 1) Undo.CollapseUndoOperations(previousGroup);
                        nudgeGroup = Undo.GetCurrentGroup(); nudgeContext = context; lastNudge = EditorApplication.timeSinceStartup; }); e.Use();
                }
            }
        }
        private void DrawSceneReferences()
        {
            if (!UGUILayoutRuntime.Enabled || string.IsNullOrEmpty(documentId) || Event.current.type != EventType.Repaint) return;
            var doc = UGUILayoutRuntime.QueryDocuments().documents.FirstOrDefault(x => x.documentId == documentId);
            if (doc == null || !(UGUILayoutIdentity.Resolve(doc.rootId) is RectTransform root)) return;
            if (!referenceMaterial)
            {
                var shader = Shader.Find("UI/Default"); if (!shader) return;
                referenceMaterial = new Material(shader) { hideFlags = HideFlags.HideAndDontSave };
                referenceMaterial.SetInt("unity_GUIZTestMode", (int)UnityEngine.Rendering.CompareFunction.Always);
                referenceQuad = new Mesh { hideFlags = HideFlags.HideAndDontSave };
                referenceQuad.vertices = new[] { new Vector3(-.5f, -.5f), new Vector3(-.5f, .5f), new Vector3(.5f, .5f), new Vector3(.5f, -.5f) };
                referenceQuad.uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right }; referenceQuad.colors = Enumerable.Repeat(Color.white, 4).ToArray(); referenceQuad.triangles = new[] { 0, 1, 2, 0, 2, 3 };
            }
            foreach (var reference in doc.references.Where(x => x.visible))
            {
                var texture = UGUILayoutRuntime.ReferenceTextureFor(reference.id); if (!texture) continue;
                referenceMaterial.mainTexture = texture; referenceMaterial.color = new Color(1, 1, 1, reference.opacity);
                if (referenceMaterial.SetPass(0)) Graphics.DrawMeshNow(referenceQuad, root.localToWorldMatrix * Matrix4x4.TRS(new Vector3(reference.x, reference.y, 0), Quaternion.Euler(0, 0, reference.rotation), new Vector3(reference.width, reference.height, 1)));
                Handles.Label(root.TransformPoint(new Vector3(reference.x, reference.y + reference.height * .5f, 0)), (reference.locked ? "[locked] " : "") + reference.label);
            }
        }
    }
}
