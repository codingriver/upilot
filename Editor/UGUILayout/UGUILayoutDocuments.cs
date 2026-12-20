// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.UI;

namespace CodingRiver.UPilot.UGUILayout
{
    public static partial class UGUILayoutRuntime
    {
        private static readonly Dictionary<string, LayoutDocument> Documents = new Dictionary<string, LayoutDocument>();
        private static readonly string ProjectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
        private static string DocumentDirectory => Path.Combine(ProjectRoot, ".upilot", "plugins", "ugui-layout", "documents");
        private const string DocumentsKey = "UPilot.UGUILayout.Documents.v1";
        private static void PersistDocuments() => SessionState.SetString(DocumentsKey, JsonUtility.ToJson(new LayoutDocuments { documents = Documents.Values.ToArray() }));
        private static void RestoreDocuments()
        {
            try
            {
                string json = SessionState.GetString(DocumentsKey, ""); if (json == "") return;
                foreach (var doc in JsonUtility.FromJson<LayoutDocuments>(json).documents ?? Array.Empty<LayoutDocument>())
                    if (doc.schemaVersion == 1 && !string.IsNullOrEmpty(doc.documentId) && Documents.Count < 128) Documents[doc.documentId] = doc;
            }
            catch (Exception error) { PackageDiagnostics.LogException("UGUILayout", error); }
        }
        public static LayoutDocuments QueryDocuments(string folder = "", int offset = 0, int limit = 100)
        {
            RequireMain(); if (offset < 0 || limit < 1 || limit > 500) throw new ArgumentException("UGUI_PAGE_INVALID");
            if (string.IsNullOrEmpty(folder)) return new LayoutDocuments { documents = Documents.Values.OrderBy(x => x.documentId, StringComparer.Ordinal).Skip(offset).Take(limit).Select(Clone).ToArray() };
            if (!AssetDatabase.IsValidFolder(folder)) throw new ArgumentException("UGUI_ASSET_FOLDER_REQUIRED");
            var ids = AssetDatabase.FindAssets("t:Prefab", new[] { folder }).OrderBy(x => x, StringComparer.Ordinal).Skip(offset).Take(limit);
            return new LayoutDocuments { documents = ids.Select(id => new LayoutDocument { documentId = id, assetGuid = id, assetPath = AssetDatabase.GUIDToAssetPath(id) }).ToArray() };
        }
        public static LayoutDocument AttachDocument(RectTransform root)
        {
            RequireMain(); string rootId = UGUILayoutIdentity.Id(root);
            var existing = Documents.Values.FirstOrDefault(x => x.rootId == rootId); if (existing != null) return Clone(existing);
            if (Documents.Count >= 128) throw new InvalidOperationException("UGUI_DOCUMENT_CAPACITY");
            var stage = PrefabStageUtility.GetPrefabStage(root.gameObject);
            string path = stage?.assetPath ?? PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
            string assetGuid = string.IsNullOrEmpty(path) ? "" : AssetDatabase.AssetPathToGUID(path);
            if (stage != null)
            {
                var prior = Documents.Values.FirstOrDefault(x => x.assetGuid == assetGuid && !(UGUILayoutIdentity.Resolve(x.rootId) is RectTransform previous && previous && !EditorUtility.IsPersistent(previous)));
                if (prior != null) { prior.rootId = rootId; prior.assetPath = path; PersistDocuments(); return Clone(prior); }
            }
            var document = new LayoutDocument { documentId = Guid.NewGuid().ToString("D"), rootId = rootId, assetPath = path, assetGuid = string.IsNullOrEmpty(path) ? "" : AssetDatabase.AssetPathToGUID(path) };
            Documents.Add(document.documentId, document); PersistDocuments(); return Clone(document);
        }
        private static LayoutDocument Document(string id) => Documents.TryGetValue(id ?? "", out var document) ? document : throw new InvalidOperationException("UGUI_DOCUMENT_NOT_FOUND");
        private static async Task PrepareDocument(Plan plan)
        {
            var request = plan.Request; var p = request.parameters;
            if (request.operation == "document.arrange")
            {
                if (p.columns < 1 || p.columns > 20 || p.gap < 0) throw new ArgumentException("UGUI_GRID_INVALID");
                plan.Execute = () => { int i = 0; foreach (var doc in Documents.Values.OrderBy(x => x.documentId, StringComparer.Ordinal)) { doc.x = i % p.columns * (p.width + p.gap); doc.y = i / p.columns * (p.height + p.gap); i++; } return Task.FromResult(new LayoutResult { status = "completed", message = "Gallery arrangement updated; scene objects unchanged." }); };
            }
            else if (request.operation == "document.create")
            {
                if (!UGUILayoutGeometry.Finite(p.width) || !UGUILayoutGeometry.Finite(p.height) || p.width <= 0 || p.height <= 0) throw new ArgumentException("UGUI_DOCUMENT_SIZE");
                plan.Execute = () =>
                {
                    Undo.IncrementCurrentGroup(); int group = Undo.GetCurrentGroup(); Undo.SetCurrentGroupName("UGUI create document");
                    try
                    {
                        RectTransform root;
                        if (!string.IsNullOrEmpty(p.assetGuid))
                        {
                            var template = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(p.assetGuid));
                            if (!template || !template.GetComponent<RectTransform>()) throw new InvalidOperationException("UGUI_TEMPLATE_INVALID");
                            var go = (GameObject)PrefabUtility.InstantiatePrefab(template); Undo.RegisterCreatedObjectUndo(go, "Create UGUI document"); root = (RectTransform)go.transform;
                        }
                        else
                        {
                            root = NewRect(string.IsNullOrEmpty(p.name) ? "UI" : p.name, null);
                            var canvas = Undo.AddComponent<Canvas>(root.gameObject); canvas.renderMode = RenderMode.ScreenSpaceOverlay;
                            var scaler = Undo.AddComponent<CanvasScaler>(root.gameObject); scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize; scaler.referenceResolution = new Vector2(p.width, p.height);
                            Undo.AddComponent<GraphicRaycaster>(root.gameObject); root.sizeDelta = new Vector2(p.width, p.height);
                            var content = NewRect("Content", root); Stretch(content);
                        }
                        MarkEdited(new[] { root }); var document = AttachDocument(root); Undo.CollapseUndoOperations(group);
                        return Task.FromResult(new LayoutResult { status = "completed", edited = "verified", objects = new[] { document.documentId, document.rootId } });
                    }
                    catch { Undo.RevertAllDownToGroup(group); throw; }
                };
            }
            else if (request.operation == "document.open")
            {
                string path = AssetPath(p.assetPath, p.assetGuid);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (!prefab || !prefab.GetComponent<RectTransform>()) throw new ArgumentException("UGUI_PREFAB_REQUIRED");
                CheckStageClosePolicy(p.unsavedPolicy);
                string dependency = AssetDatabase.GetAssetDependencyHash(path).ToString();
                plan.Validate = () => { if (dependency != AssetDatabase.GetAssetDependencyHash(path).ToString()) throw new InvalidOperationException("UGUI_ASSET_CHANGED"); CheckStageClosePolicy(p.unsavedPolicy); return Task.CompletedTask; };
                plan.Execute = async () =>
                {
                    ApplyStageClosePolicy(p.unsavedPolicy);
                    if (PrefabStageUtility.GetCurrentPrefabStage() != null) StageUtility.GoToMainStage();
                    var stage = PrefabStageUtility.OpenPrefab(path); if (stage == null) throw new InvalidOperationException("UGUI_OPEN_FAILED");
                    var doc = AttachDocument(stage.prefabContentsRoot.GetComponent<RectTransform>()); await LoadDocumentState(doc.documentId);
                    return new LayoutResult { status = "completed", objects = new[] { doc.documentId, doc.rootId }, message = "Opened Prefab Stage. Turn off Auto Save before explicit-save layout editing." };
                };
            }
            else
            {
                var document = Document(p.documentId); var root = request.operation == "document.close" ? UGUILayoutIdentity.Resolve(document.rootId) as RectTransform : UGUILayoutIdentity.Rect(document.rootId);
                plan.Targets = root ? new[] { root } : Array.Empty<RectTransform>(); string documentSnapshot = JsonUtility.ToJson(document);
                if (request.operation == "document.close")
                {
                    // Closing a tab never closes a global Prefab Stage or discards scene edits.
                    plan.Execute = () => { ReleaseDocumentReferences(document); Documents.Remove(document.documentId); PersistDocuments(); return Task.FromResult(new LayoutResult { status = "completed", message = "Closed document tab; native Stage and unsaved scene content retained." }); };
                }
                else if (request.operation == "document.reload")
                {
                    if (string.IsNullOrEmpty(document.assetPath)) throw new InvalidOperationException("UGUI_DOCUMENT_NOT_SAVED");
                    CheckStageClosePolicy(p.unsavedPolicy);
                    plan.Execute = () => { ApplyStageClosePolicy(p.unsavedPolicy); StageUtility.GoToMainStage(); var stage = PrefabStageUtility.OpenPrefab(document.assetPath); if (stage == null) throw new InvalidOperationException("UGUI_RELOAD_FAILED"); document.rootId = UGUILayoutIdentity.Id(stage.prefabContentsRoot.GetComponent<RectTransform>()); return Task.FromResult(new LayoutResult { status = "completed", objects = new[] { document.rootId } }); };
                }
                else if (request.operation == "document.save" || request.operation == "document.saveAs")
                {
                    RequireWritable(root, false, p.persistencePolicy);
                    string path = request.operation == "document.save" ? document.assetPath : AssetPath(p.assetPath, "");
                    if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("UGUI_SAVE_PATH_REQUIRED");
                    path = AssetPath(path, "");
                    if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("UGUI_PREFAB_EXTENSION_REQUIRED");
                    if (!AssetDatabase.IsValidFolder(Path.GetDirectoryName(path).Replace('\\', '/'))) throw new InvalidOperationException("UGUI_SAVE_FOLDER_REQUIRED");
                    if (AssetDatabase.LoadMainAssetAtPath(path) && !AssetDatabase.IsOpenForEdit(path)) throw new InvalidOperationException("UGUI_ASSET_READ_ONLY");
                    string full = Path.Combine(ProjectRoot, path); byte[] original = await Task.Run(() => File.Exists(full) ? File.ReadAllBytes(full) : null);
                    if (original != null && request.operation == "document.saveAs" && !p.overwrite) throw new InvalidOperationException("UGUI_OVERWRITE_NOT_SELECTED");
                    if (p.saveMode != "prefab" && p.saveMode != "variant") throw new ArgumentException("UGUI_SAVE_MODE_INVALID");
                    if (p.saveMode == "variant" && !PrefabUtility.IsPartOfPrefabInstance(root)) throw new InvalidOperationException("UGUI_VARIANT_REQUIRES_CONNECTED_BASE_INSTANCE");
                    string beforeHash = BytesHash(original);
                    plan.Validate = async () => { string current = await Task.Run(() => BytesHash(File.Exists(full) ? File.ReadAllBytes(full) : null)); if (beforeHash != current || documentSnapshot != JsonUtility.ToJson(document)) throw new InvalidOperationException("UGUI_SAVE_CONFLICT"); RequireWritable(root, false, p.persistencePolicy); };
                    plan.Execute = async () =>
                    {
                        string backup = Path.Combine(ProjectRoot, ".upilot", "backups", "ugui-layout", ActiveId, Path.GetFileName(path));
                        if (original != null) await Task.Run(() => { Directory.CreateDirectory(Path.GetDirectoryName(backup)); File.WriteAllBytes(backup, original); if (BytesHash(File.ReadAllBytes(backup)) != beforeHash) throw new IOException("UGUI_BACKUP_VERIFY_FAILED"); });
                        string finalHash = await Task.Run(() => BytesHash(File.Exists(full) ? File.ReadAllBytes(full) : null));
                        if (finalHash != beforeHash) throw new IOException("UGUI_SAVE_CONFLICT");
                        ActiveToken.ThrowIfCancellationRequested();
                        plan.OwnerGuard?.Invoke();
                        // No await between final identity check and the Unity save API.
                        if (plan.Fingerprint != Fingerprint(plan.Targets)) throw new InvalidOperationException("UGUI_PLAN_STALE");
                        bool success;
                        var saved = request.operation == "document.save" ? PrefabUtility.SaveAsPrefabAsset(root.gameObject, path, out success) : SavePrefabKind(root.gameObject, path, p.saveMode, out success);
                        if (!success || !saved) throw new IOException("UGUI_PREFAB_SAVE_FAILED");
                        string expected = AssetDatabase.AssetPathToGUID(path);
                        byte[] bytes = await Task.Run(() => File.ReadAllBytes(full));
                        var loaded = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                        if (bytes.Length == 0 || expected != AssetDatabase.AssetPathToGUID(path) || !loaded || loaded.GetComponentsInChildren<RectTransform>(true).Length != root.GetComponentsInChildren<RectTransform>(true).Length) throw new IOException("UGUI_PREFAB_READBACK_FAILED");
                        if (request.operation == "document.saveAs" && (PrefabUtility.GetPrefabAssetType(loaded) == PrefabAssetType.Variant) != (p.saveMode == "variant")) throw new IOException("UGUI_PREFAB_KIND_READBACK_FAILED");
                        document.assetPath = path; document.assetGuid = expected;
                        await SaveDocumentState(document);
                        return new LayoutResult { status = "completed", saved = "verified", message = "Prefab read back; Unity Stage may retain its dirty indicator. File save is separate from Undo.", objects = new[] { expected, BytesHash(bytes), backup } };
                    };
                }
                else throw new ArgumentException("UGUI_DOCUMENT_ACTION_INVALID");
            }
            plan.View.changes = new[] { new LayoutChange { targetId = p.documentId, property = request.operation, before = "", after = p.assetPath + p.name } };
        }
        private static string AssetPath(string path, string guid)
        {
            if (!string.IsNullOrEmpty(guid)) path = AssetDatabase.GUIDToAssetPath(guid);
            path = (path ?? "").Replace('\\', '/');
            if (!path.StartsWith("Assets/", StringComparison.Ordinal) || path.Split('/').Any(x => x == ".." || x == ".") || Path.IsPathRooted(path)) throw new ArgumentException("UGUI_ASSETS_PATH_REQUIRED");
            return path;
        }
        private static string BytesHash(byte[] bytes)
        {
            if (bytes == null) return "missing";
            using (var hash = System.Security.Cryptography.SHA256.Create()) return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
        private static void CheckStageClosePolicy(string policy)
        {
            if (policy != "cancel" && policy != "save" && policy != "discard") throw new ArgumentException("UGUI_UNSAVED_POLICY_INVALID");
            var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage != null && stage.scene.isDirty && policy == "cancel") throw new InvalidOperationException("UGUI_STAGE_DIRTY: Explicit save or discard policy required.");
            if (stage != null && stage.scene.isDirty && policy == "save" && !AssetDatabase.IsOpenForEdit(stage.assetPath)) throw new InvalidOperationException("UGUI_ASSET_READ_ONLY");
        }
        private static void ApplyStageClosePolicy(string policy)
        {
            CheckStageClosePolicy(policy); var stage = PrefabStageUtility.GetCurrentPrefabStage();
            if (stage == null || !stage.scene.isDirty) return;
            if (policy == "save")
            {
                var saved = PrefabUtility.SaveAsPrefabAsset(stage.prefabContentsRoot, stage.assetPath, out bool success);
                if (!success || !saved) throw new IOException("UGUI_STAGE_SAVE_FAILED");
            }
            // The explicit policy has now handled dirty contents; suppress a second modal prompt.
            stage.ClearDirtiness();
        }
        private static GameObject SavePrefabKind(GameObject root, string path, string mode, out bool success)
        {
            if (mode == "variant" || !PrefabUtility.IsPartOfPrefabInstance(root)) return PrefabUtility.SaveAsPrefabAsset(root, path, out success);
            // A plain Save As from an instance must not silently create a Variant or unpack the user's instance.
            var scene = EditorSceneManager.NewPreviewScene();
            try
            {
                var clone = UnityEngine.Object.Instantiate(root); UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(clone, scene);
                clone.name = root.name;
                if (PrefabUtility.IsPartOfPrefabInstance(clone)) PrefabUtility.UnpackPrefabInstance(clone, PrefabUnpackMode.OutermostRoot, InteractionMode.AutomatedAction);
                return PrefabUtility.SaveAsPrefabAsset(clone, path, out success);
            }
            finally { EditorSceneManager.ClosePreviewScene(scene); }
        }
        private static async Task SaveDocumentState(LayoutDocument document)
        {
            PersistDocuments();
            // External reference paths stay in local EditorPrefs, not the shared document.
            var copy = Clone(document); copy.rootId = "";
            copy.references = copy.references.Where(x => x.source.StartsWith("Assets/", StringComparison.Ordinal)).ToArray();
            string key = string.IsNullOrEmpty(document.assetGuid) ? document.documentId : document.assetGuid;
            string json = JsonUtility.ToJson(copy, true); string directory = DocumentDirectory;
            await Task.Run(() => { Directory.CreateDirectory(directory); AtomicWrite(Path.Combine(directory, key + ".json"), json); });
            EditorPrefs.SetString("UPilot.UGUILayout.Local." + Hash(ProjectRoot) + "." + key, JsonUtility.ToJson(document));
        }
        private static async Task LoadDocumentState(string id)
        {
            var document = Document(id); string key = document.assetGuid;
            string local = EditorPrefs.GetString("UPilot.UGUILayout.Local." + Hash(ProjectRoot) + "." + key, "");
            string path = Path.Combine(DocumentDirectory, key + ".json");
            string text = !string.IsNullOrEmpty(local) ? local : await Task.Run(() => File.Exists(path) ? File.ReadAllText(path) : "");
            if (string.IsNullOrEmpty(text)) return;
            var stored = JsonUtility.FromJson<LayoutDocument>(text);
            if (stored.schemaVersion != 1 || stored.assetGuid != key) throw new InvalidDataException("UGUI_DOCUMENT_SCHEMA_OR_ID_MISMATCH");
            document.references = stored.references ?? Array.Empty<LayoutReference>(); document.x = stored.x; document.y = stored.y;
        }
        private static void AtomicWrite(string path, string contents)
        {
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { File.WriteAllText(temp, contents, new System.Text.UTF8Encoding(false)); if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path); if (File.ReadAllText(path) != contents) throw new IOException("UGUI_DOCUMENT_READBACK_FAILED"); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
