// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace CodingRiver.UPilot.UGUILayout
{
    public static partial class UGUILayoutRuntime
    {
        private sealed class ReferenceTexture { internal Texture2D Texture; internal long Bytes; internal string Hash; }
        private static readonly Dictionary<string, ReferenceTexture> ReferenceTextures = new Dictionary<string, ReferenceTexture>();
        private const long TextureBudget = 128L * 1024 * 1024;
        public static LayoutReferences QueryReferences(string documentId) => new LayoutReferences { references = Document(documentId).references.Select(Clone).ToArray() };
        public static Texture2D ReferenceTextureFor(string id) => ReferenceTextures.TryGetValue(id, out var value) ? value.Texture : null;
        private static async Task PrepareReference(Plan plan)
        {
            var p = plan.Request.parameters; var doc = Document(p.documentId); string before = JsonUtility.ToJson(doc);
            if (p.opacity < 0 || p.opacity > 1 || !UGUILayoutGeometry.Finite(p.opacity) || !UGUILayoutGeometry.Finite(p.x) || !UGUILayoutGeometry.Finite(p.y) || !UGUILayoutGeometry.Finite(p.rotation)) throw new ArgumentException("UGUI_REFERENCE_VALUES_INVALID");
            LayoutReference reference;
            byte[] imageBytes = null; string imageHash = null; int imageWidth = 0, imageHeight = 0;
            if (plan.Request.operation == "reference.add")
            {
                if (doc.references.Length >= 8) throw new InvalidOperationException("UGUI_REFERENCE_LIMIT");
                string source = p.assetPath;
                if (string.IsNullOrWhiteSpace(source)) throw new ArgumentException("UGUI_REFERENCE_PATH_REQUIRED");
                string full = Path.GetFullPath(Path.IsPathRooted(source) ? source : Path.Combine(ProjectRoot, source));
                if (!Path.IsPathRooted(source)) source = AssetPath(source, "");
                imageBytes = await ReadReferenceBytes(full); (imageWidth, imageHeight) = ImageDimensions(imageBytes);
                plan.RetainedBytes = imageBytes.LongLength;
                imageHash = BytesHash(imageBytes);
                if (ReferenceTextures.Values.Sum(x => x.Bytes) + (long)imageWidth * imageHeight * 4 > TextureBudget) throw new InvalidOperationException("UGUI_REFERENCE_MEMORY_BUDGET");
                reference = new LayoutReference { id = Guid.NewGuid().ToString("D"), source = source.StartsWith("Assets/", StringComparison.Ordinal) ? source : full, hash = imageHash, label = p.name,
                    width = p.nativeSize ? imageWidth : p.width, height = p.nativeSize ? imageHeight : p.height, pixelWidth = imageWidth, pixelHeight = imageHeight };
                plan.Validate = async () => { if (before != JsonUtility.ToJson(doc) || imageHash != BytesHash(await ReadReferenceBytes(full))) throw new InvalidOperationException("UGUI_REFERENCE_CHANGED"); };
            }
            else
            {
                reference = doc.references.FirstOrDefault(x => x.id == p.referenceImageId);
                if (reference == null) throw new InvalidOperationException("UGUI_REFERENCE_NOT_FOUND");
                if (plan.Request.operation == "reference.import") { await PrepareReferenceImport(plan, doc, reference); return; }
                if (reference.locked && plan.Request.operation == "reference.update" && p.locked) throw new InvalidOperationException("UGUI_REFERENCE_LOCKED: Unlock before modifying.");
                plan.Validate = () => { if (before != JsonUtility.ToJson(doc)) throw new InvalidOperationException("UGUI_REFERENCE_CHANGED"); return Task.CompletedTask; };
                if (plan.Request.operation == "reference.update" && (p.nativeSize || p.mode == "fit"))
                {
                    string source = Path.IsPathRooted(reference.source) ? reference.source : Path.Combine(ProjectRoot, reference.source);
                    byte[] sourceBytes = await ReadReferenceBytes(source); (imageWidth, imageHeight) = ImageDimensions(sourceBytes);
                    if (BytesHash(sourceBytes) != reference.hash) throw new InvalidDataException("UGUI_REFERENCE_SOURCE_CHANGED");
                    p.width = imageWidth; p.height = imageHeight;
                    plan.Validate = async () => { if (before != JsonUtility.ToJson(doc) || BytesHash(await ReadReferenceBytes(source)) != reference.hash) throw new InvalidOperationException("UGUI_REFERENCE_CHANGED"); };
                }
            }
            if (p.mode == "fit" && plan.Request.operation != "reference.remove")
            {
                var rect = UGUILayoutIdentity.Rect(doc.rootId).rect;
                float scale = Mathf.Min(rect.width / imageWidth, rect.height / imageHeight);
                if (!UGUILayoutGeometry.Finite(scale) || scale <= 0) throw new InvalidOperationException("UGUI_REFERENCE_FIT_INVALID");
                p.width = imageWidth * scale; p.height = imageHeight * scale; p.x = p.y = 0; p.nativeSize = false;
            }
            if (plan.Request.operation != "reference.remove" && (p.width <= 0 || p.height <= 0 || !UGUILayoutGeometry.Finite(p.width) || !UGUILayoutGeometry.Finite(p.height))) throw new ArgumentException("UGUI_REFERENCE_SIZE_INVALID");
            var finalReference = reference;
            plan.View.changes = new[] { new LayoutChange { targetId = reference.id, property = plan.Request.operation, before = before, after = JsonUtility.ToJson(p) } };
            plan.Execute = async () =>
            {
                if (plan.Request.operation == "reference.remove")
                {
                    doc.references = doc.references.Where(x => x.id != finalReference.id).ToArray(); ReleaseReference(finalReference.id);
                }
                else
                {
                    if (imageBytes != null)
                    {
                        if (ReferenceTextures.Values.Sum(x => x.Bytes) + (long)imageWidth * imageHeight * 4 > TextureBudget) throw new InvalidOperationException("UGUI_REFERENCE_MEMORY_BUDGET");
                        var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                        try { if (!ImageConversion.LoadImage(texture, imageBytes, true)) throw new InvalidDataException("UGUI_IMAGE_DECODE_FAILED"); ReferenceTextures.Add(finalReference.id, new ReferenceTexture { Texture = texture, Bytes = (long)imageWidth * imageHeight * 4, Hash = imageHash }); }
                        catch { UnityEngine.Object.DestroyImmediate(texture); throw; }
                        doc.references = doc.references.Concat(new[] { finalReference }).ToArray();
                    }
                    finalReference.x = p.x; finalReference.y = p.y; finalReference.rotation = p.rotation; finalReference.opacity = p.opacity; finalReference.visible = p.visible; finalReference.locked = p.locked;
                    finalReference.label = p.name;
                    if (imageWidth > 0) { finalReference.pixelWidth = imageWidth; finalReference.pixelHeight = imageHeight; }
                    if (!p.nativeSize || imageBytes == null) { finalReference.width = p.width; finalReference.height = p.height; }
                    if (p.nativeSize && imageBytes == null && ReferenceTextures.TryGetValue(finalReference.id, out var cached)) { finalReference.width = cached.Texture.width; finalReference.height = cached.Texture.height; }
                    if (p.mode == "reorder")
                    {
                        var ordered = doc.references.ToList(); ordered.Remove(finalReference);
                        if (p.direction == "first") ordered.Insert(0, finalReference); else if (p.direction == "last") ordered.Add(finalReference); else throw new ArgumentException("UGUI_REFERENCE_ORDER_INVALID");
                        doc.references = ordered.ToArray();
                    }
                }
                await SaveDocumentState(doc);
                return new LayoutResult { status = "completed", saved = "verified", objects = new[] { finalReference.id }, message = "Editor reference state saved; business objects unchanged." };
            };
        }
        private static async Task PrepareReferenceImport(Plan plan, LayoutDocument document, LayoutReference reference)
        {
            var p = plan.Request.parameters; var root = UGUILayoutIdentity.Rect(document.rootId);
            if (plan.Request.targets == null || plan.Request.targets.Length > 1) throw new ArgumentException("UGUI_IMPORT_ONE_PARENT_REQUIRED");
            var parent = plan.Request.targets.Length == 1 ? UGUILayoutIdentity.Rect(plan.Request.targets[0]) : root;
            if (parent != root && !parent.IsChildOf(root)) throw new InvalidOperationException("UGUI_IMPORT_PARENT_OUTSIDE_DOCUMENT");
            RequireWritable(parent, false, p.persistencePolicy);
            string path = AssetPath(p.assetPath, ""), full = Path.Combine(ProjectRoot, path);
            if (!AssetDatabase.IsValidFolder(Path.GetDirectoryName(path).Replace('\\', '/'))) throw new ArgumentException("UGUI_IMPORT_FOLDER_REQUIRED");
            string source = Path.IsPathRooted(reference.source) ? reference.source : Path.Combine(ProjectRoot, reference.source);
            byte[] bytes = await ReadReferenceBytes(source); var dimensions = ImageDimensions(bytes);
            if (BytesHash(bytes) != reference.hash) throw new InvalidDataException("UGUI_REFERENCE_SOURCE_CHANGED");
            string extension = Path.GetExtension(path).ToLowerInvariant();
            if (bytes[0] == 137 ? extension != ".png" : extension != ".jpg" && extension != ".jpeg") throw new ArgumentException("UGUI_IMPORT_EXTENSION_MUST_MATCH_SOURCE");
            var original = await Task.Run(() => File.Exists(full) ? File.ReadAllBytes(full) : null);
            var originalMeta = await Task.Run(() => File.Exists(full + ".meta") ? File.ReadAllBytes(full + ".meta") : null);
            plan.RetainedBytes = bytes.LongLength + (original?.LongLength ?? 0) + (originalMeta?.LongLength ?? 0);
            if (original != null && !p.overwrite) throw new InvalidOperationException("UGUI_OVERWRITE_NOT_SELECTED");
            if (original != null && !AssetDatabase.IsOpenForEdit(path)) throw new InvalidOperationException("UGUI_ASSET_READ_ONLY");
            string before = BytesHash(original), beforeMeta = BytesHash(originalMeta); plan.Targets = plan.WriteTargets = new[] { parent };
            plan.View.changes = new[] { new LayoutChange { targetId = UGUILayoutIdentity.Id(parent), property = "importSpriteAndCreateImage", before = original == null ? "missing" : "existing texture and importer", after = path } };
            plan.View.warnings = new[] { "Creates a project Sprite asset and a real UI Image. Asset writes/importer changes are separate from the Image's Undo group." };
            plan.Validate = async () => {
                var values = await Task.Run(() => new[] { BytesHash(File.Exists(full) ? File.ReadAllBytes(full) : null), BytesHash(File.Exists(full + ".meta") ? File.ReadAllBytes(full + ".meta") : null), BytesHash(File.ReadAllBytes(source)) });
                if (values[0] != before || values[1] != beforeMeta || values[2] != reference.hash) throw new InvalidOperationException("UGUI_IMPORT_SOURCE_OR_DESTINATION_CHANGED");
            };
            plan.Execute = async () => {
                plan.OwnerGuard?.Invoke(); ActiveToken.ThrowIfCancellationRequested();
                string backup = Path.Combine(ProjectRoot, ".upilot/backups/ugui-layout", ActiveId, Path.GetFileName(path));
                await Task.Run(() => {
                    if (BytesHash(File.Exists(full) ? File.ReadAllBytes(full) : null) != before || BytesHash(File.Exists(full + ".meta") ? File.ReadAllBytes(full + ".meta") : null) != beforeMeta) throw new IOException("UGUI_IMPORT_CONFLICT");
                    if (original != null) { Directory.CreateDirectory(Path.GetDirectoryName(backup)); File.WriteAllBytes(backup, original); if (originalMeta != null) File.WriteAllBytes(backup + ".meta", originalMeta); if (BytesHash(File.ReadAllBytes(backup)) != before) throw new IOException("UGUI_IMPORT_BACKUP_FAILED"); }
                    string temporary = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try { File.WriteAllBytes(temporary, bytes); if (File.Exists(full)) File.Replace(temporary, full, null); else File.Move(temporary, full); if (BytesHash(File.ReadAllBytes(full)) != reference.hash) throw new IOException("UGUI_IMPORT_READBACK_FAILED"); }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                });
                plan.OwnerGuard?.Invoke(); ActiveToken.ThrowIfCancellationRequested();
                if (plan.Fingerprint != Fingerprint(plan.Targets)) throw new InvalidOperationException("UGUI_IMPORT_TARGET_CHANGED_AFTER_FILE_WRITE");
                AssetDatabase.ImportAsset(path, ImportAssetOptions.ForceSynchronousImport);
                var importer = AssetImporter.GetAtPath(path) as TextureImporter; if (!importer) throw new InvalidOperationException("UGUI_TEXTURE_IMPORTER_REQUIRED");
                importer.textureType = TextureImporterType.Sprite; importer.spriteImportMode = SpriteImportMode.Single; importer.SaveAndReimport();
                var sprite = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Sprite>().Single();
                var created = new List<RectTransform>();
                var result = ExecuteUndo(plan, new List<Action> { () => {
                    var rect = CreateWidget(parent, new LayoutParameters { widget = "image", name = string.IsNullOrEmpty(p.name) ? Path.GetFileNameWithoutExtension(path) : p.name, width = p.nativeSize ? dimensions.width : reference.width, height = p.nativeSize ? dimensions.height : reference.height });
                    rect.anchoredPosition = new Vector2(reference.x, reference.y); rect.localRotation = Quaternion.Euler(0, 0, reference.rotation); rect.GetComponent<Image>().sprite = sprite; created.Add(rect);
                } }, created, () => { if (created.Count != 1 || created[0].GetComponent<Image>().sprite != sprite) throw new InvalidOperationException("UGUI_IMPORTED_IMAGE_READBACK_FAILED"); });
                result.saved = "verified"; result.message = "Sprite bytes and importer verified; asset import is separate from the UI Undo result."; return result;
            };
        }
        public static async Task LoadReferenceTextureAsync(string documentId, string referenceId)
        {
            Admit(); var reference = Document(documentId).references.FirstOrDefault(x => x.id == referenceId) ?? throw new ArgumentException("UGUI_REFERENCE_NOT_FOUND");
            if (ReferenceTextures.ContainsKey(referenceId)) return;
            busy = true;
            try
            {
                string source = Path.IsPathRooted(reference.source) ? reference.source : Path.Combine(ProjectRoot, reference.source);
                byte[] bytes = await ReadReferenceBytes(source); var dimensions = ImageDimensions(bytes);
                if (BytesHash(bytes) != reference.hash) throw new InvalidDataException("UGUI_REFERENCE_SOURCE_CHANGED");
                long cost = (long)dimensions.width * dimensions.height * 4;
                if (!enabled || ReferenceTextures.Values.Sum(x => x.Bytes) + cost > TextureBudget) throw new InvalidOperationException("UGUI_REFERENCE_UNAVAILABLE_OR_BUDGET");
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false) { hideFlags = HideFlags.HideAndDontSave };
                try { if (!ImageConversion.LoadImage(texture, bytes, true)) throw new InvalidDataException("UGUI_IMAGE_DECODE_FAILED"); ReferenceTextures.Add(referenceId, new ReferenceTexture { Texture = texture, Bytes = cost, Hash = reference.hash }); }
                catch { UnityEngine.Object.DestroyImmediate(texture); throw; }
            }
            catch (Exception ex) { PackageDiagnostics.LogException("UGUILayout", ex); throw; }
            finally { busy = false; }
        }
        private static Task<byte[]> ReadReferenceBytes(string path) => Task.Run(() => {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            { if (stream.Length > 32L * 1024 * 1024 || stream.Length < 16) throw new InvalidDataException("UGUI_IMAGE_FILE_BOUNDS"); var bytes = new byte[(int)stream.Length]; int at = 0; while (at < bytes.Length) { int count = stream.Read(bytes, at, bytes.Length - at); if (count == 0) throw new EndOfStreamException("UGUI_IMAGE_CHANGED"); at += count; } if (stream.ReadByte() != -1) throw new InvalidDataException("UGUI_IMAGE_CHANGED"); return bytes; }
        });
        public static (int width, int height) ImageDimensions(byte[] bytes)
        {
            int width = 0, height = 0;
            if (bytes == null) throw new InvalidDataException("UGUI_IMAGE_MISSING");
            if (bytes.Length >= 33 && bytes.Take(8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) && ReadBig(bytes, 8, 4) == 13 && bytes[12] == 73 && bytes[13] == 72 && bytes[14] == 68 && bytes[15] == 82)
            { width = ReadBig(bytes, 16, 4); height = ReadBig(bytes, 20, 4); }
            else if (bytes.Length > 4 && bytes[0] == 255 && bytes[1] == 216)
            {
                int at = 2;
                while (at + 4 < bytes.Length)
                {
                    if (bytes[at++] != 255) throw new InvalidDataException("UGUI_JPEG_HEADER_INVALID");
                    while (at < bytes.Length && bytes[at] == 255) at++;
                    if (at >= bytes.Length) break;
                    int marker = bytes[at++]; if (marker == 217 || marker == 218) break;
                    if (marker >= 208 && marker <= 215) continue;
                    int length = ReadBig(bytes, at, 2);
                    if (length < 2 || at + length > bytes.Length) throw new InvalidDataException("UGUI_JPEG_SEGMENT_INVALID");
                    if ((marker >= 192 && marker <= 195) || (marker >= 197 && marker <= 199) || (marker >= 201 && marker <= 203) || (marker >= 205 && marker <= 207)) { if (length < 8) break; height = ReadBig(bytes, at + 3, 2); width = ReadBig(bytes, at + 5, 2); break; }
                    at += length;
                }
            }
            if (width < 1 || height < 1 || width > 4096 || height > 4096) throw new InvalidDataException("UGUI_IMAGE_DIMENSIONS_UNSUPPORTED: PNG/JPEG, at most 4096 x 4096.");
            return (width, height);
        }
        private static int ReadBig(byte[] bytes, int at, int length) { if (at < 0 || at + length > bytes.Length) throw new InvalidDataException("UGUI_IMAGE_TRUNCATED"); int value = 0; checked { for (int i = 0; i < length; i++) value = value * 256 + bytes[at + i]; } return value; }
        private static void ReleaseReference(string id) { if (!ReferenceTextures.TryGetValue(id, out var value)) return; if (value.Texture) UnityEngine.Object.DestroyImmediate(value.Texture); ReferenceTextures.Remove(id); }
        private static void ReleaseDocumentReferences(LayoutDocument document) { foreach (var reference in document.references) ReleaseReference(reference.id); }
        private static void CloseReferenceResources() { foreach (var id in ReferenceTextures.Keys.ToArray()) ReleaseReference(id); }
    }
}
