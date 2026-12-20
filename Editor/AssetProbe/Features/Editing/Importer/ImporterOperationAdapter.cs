using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    [InitializeOnLoad]
    internal sealed class ImporterOperationAdapter : IAssetOperationAdapter
    {
        private sealed class Plan
        {
            internal object Parameters;
            internal string[] Paths;
            internal Dictionary<string, string> Baseline;
            internal Dictionary<string, string> Before = new Dictionary<string, string>(StringComparer.Ordinal);
            internal Dictionary<string, string[]> Subassets = new Dictionary<string, string[]>(StringComparer.Ordinal);
        }
        private readonly string id;
        static ImporterOperationAdapter()
        {
            foreach (string id in new[] { "texture_importer", "texture_platform_clear", "model_importer" }) AssetOperationService.Register(new ImporterOperationAdapter(id));
        }
        private ImporterOperationAdapter(string operationId) { id = operationId; }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor { id = id, version = "1", label = id, kind = "write", available = true,
            previewRequired = true, previewKind = "full", targets = "Explicit Assets importers", effects = "Selected importer fields and one reimport per changed asset; subasset identities observed.",
            limitation = "Import callbacks may create additional outputs; external/dynamic reference impact is unknown. No retry or cross-reload continuation.",
            parameterType = (id == "model_importer" ? typeof(ModelImporterParameters) : id == "texture_platform_clear" ? typeof(TexturePlatformClearParameters) : typeof(TextureImporterParameters)).AssemblyQualifiedName,
            schema = id == "model_importer" ? AssetExecutionJson.Schema<ModelImporterParameters>() : id == "texture_platform_clear" ? AssetExecutionJson.Schema<TexturePlatformClearParameters>() : AssetExecutionJson.Schema<TextureImporterParameters>() };

        public IEnumerator Preview(AssetOperationContext context, string json)
        {
            object parameters;
            string[] paths;
            bool recursive;
            if (id == "model_importer")
            {
                var value = AssetExecutionJson.Read<ModelImporterParameters>(json);
                if (!value.setReadWrite && !value.setMaterialImportMode && !value.setImportAnimation) throw new ArgumentException("No importer fields selected.");
                if (value.setMaterialImportMode) Parse<ModelImporterMaterialImportMode>(value.materialImportMode);
                parameters = value; paths = value.paths; recursive = value.recursive;
            }
            else if (id == "texture_platform_clear")
            {
                var value = AssetExecutionJson.Read<TexturePlatformClearParameters>(json);
                if (value.platforms == null || value.platforms.Length == 0 || value.platforms.Any(string.IsNullOrWhiteSpace) || value.platforms.Distinct().Count() != value.platforms.Length)
                    throw new ArgumentException("Explicit unique platform names are required.");
                parameters = value; paths = value.paths; recursive = value.recursive;
            }
            else
            {
                var value = AssetExecutionJson.Read<TextureImporterParameters>(json);
                Validate(value);
                parameters = value; paths = value.paths; recursive = value.recursive;
            }
            var plan = new Plan { Parameters = parameters, Paths = AssetOperationAssets.Expand(paths, recursive, path =>
                id == "model_importer" ? AssetImporter.GetAtPath(path) is ModelImporter : AssetImporter.GetAtPath(path) is TextureImporter) };
            var hash = AssetOperationAssets.HashAsync(plan.Paths); context.WaitFor(hash); yield return null;
            plan.Baseline = hash.GetAwaiter().GetResult();
            int inspected = 0;
            foreach (string path in plan.Paths)
            {
                context.Boundary(); context.CurrentPath = path;
                AssetOperationAssets.RequireClean(path);
                var importer = AssetImporter.GetAtPath(path);
                if (EditorUtility.IsDirty(importer)) throw new InvalidOperationException("dirty_document: " + path);
                plan.Before[path] = EditorJsonUtility.ToJson(importer);
                plan.Subassets[path] = Subassets(path);
                string before = SelectedValues(importer, parameters, false);
                string after = SelectedValues(importer, parameters, true);
                if (before != after) context.AddItem(new AssetOperationItem { itemId = path, assetPath = path, propertyPath = "importer", beforeJson = before, afterJson = after, kind = "effect" });
                context.SetProgress(++inspected, plan.Paths.Length);
                yield return null;
            }
            var final = AssetOperationAssets.HashAsync(plan.Paths); context.WaitFor(final); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, final.GetAwaiter().GetResult());
            context.CompletePreview(plan);
        }

        public IEnumerator Execute(AssetOperationContext context, object frozenPlan)
        {
            var plan = (Plan)frozenPlan;
            string[] changed = context.Items.Where(item => item.selected).Select(item => item.assetPath).ToArray();
            var check = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false, changed); context.WaitFor(check); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, check.GetAwaiter().GetResult());
            foreach (string path in changed)
            {
                context.Boundary(); context.CurrentPath = path;
                AssetOperationAssets.RequireClean(path); AssetOperationAssets.RequireWritable(path);
                var importer = AssetImporter.GetAtPath(path);
                if (EditorUtility.IsDirty(importer) || EditorJsonUtility.ToJson(importer) != plan.Before[path]) throw new InvalidOperationException("baseline_changed: importer " + path);
                var item = context.Items.Single(row => row.assetPath == path);
                context.Boundary();
                Apply(importer, plan.Parameters);
                string expected = SelectedValues(importer, plan.Parameters, false);
                if (expected != item.afterJson) throw new InvalidOperationException("importer_assignment_rejected: " + path);
                string unselected = UnselectedValues(importer, plan.Parameters);
                context.BeginOwnedEditorTransition();
                context.MarkEffectDispatched();
                // Do not add retry/import/readback to the failure path.
                importer.SaveAndReimport();
                context.MarkSaved(); item.status = "saved";
                var waiting = context.WaitForOwnedEditorTransition(); while (waiting.MoveNext()) yield return waiting.Current;
                context.EndOwnedEditorTransition();
                importer = AssetImporter.GetAtPath(path);
                string actualSelected = SelectedValues(importer, plan.Parameters, false), actualUnselected = UnselectedValues(importer, plan.Parameters);
                if (actualSelected != expected || actualUnselected != unselected)
                {
                    string difference = actualSelected != expected ? "selected " + FirstLineDifference(expected, actualSelected) :
                        "serialized " + FirstJsonDifference(unselected, actualUnselected);
                    item.reason = "verification_failed: " + difference;
                    throw new InvalidOperationException("verification_failed: importer fields " + path + " | " + difference);
                }
                string[] actualSubassets = Subassets(path);
                string outputEvidence = plan.Parameters is ModelImporterParameters model ? VerifyModelOutputIdentities(model,
                    plan.Before[path], EditorJsonUtility.ToJson(importer), plan.Subassets[path], actualSubassets) : "";
                item.reason = plan.Subassets[path].SequenceEqual(actualSubassets) ? "subasset_identity_unchanged; external_callback_outputs_unknown" :
                    "subasset_identity_changed: before=" + string.Join(",", plan.Subassets[path]) + " after=" + string.Join(",", actualSubassets) + "; dependent_reference_safety_unknown";
                item.reason += outputEvidence;
                item.status = "verified"; context.MarkVerified();
                var observed = AssetOperationAssets.HashAsync(new[] { path }); context.WaitFor(observed); yield return null;
                foreach (var pair in observed.GetAwaiter().GetResult()) plan.Baseline[pair.Key] = pair.Value;
            }
            var final = AssetOperationAssets.HashAsync(plan.Baseline.Keys, false); context.WaitFor(final); yield return null;
            AssetOperationAssets.RequireSame(plan.Baseline, final.GetAwaiter().GetResult());
            context.MarkEffectsVerified();
        }

        private static T Parse<T>(string value) where T : struct
        { if (!Enum.TryParse(value, false, out T parsed) || !Enum.IsDefined(typeof(T), parsed)) throw new ArgumentException("Unsupported " + typeof(T).Name + ": " + value); return parsed; }
        private static void Size(int value)
        { if (value < 32 || value > 16384 || (value & (value - 1)) != 0) throw new ArgumentException("Texture maxSize must be a power of two from 32 to 16384."); }
        private static void Validate(TextureImporterParameters value)
        {
            var changes = value.changes ?? throw new ArgumentException("changes is required.");
            if (changes.setMaxSize) Size(changes.maxSize);
            if (changes.setCompression) Parse<TextureImporterCompression>(changes.compression);
            if (!changes.setMaxSize && !changes.setCompression && !changes.setMipMap && !changes.setReadWrite && (value.platforms == null || value.platforms.Length == 0))
                throw new ArgumentException("No importer fields selected.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var platform in value.platforms ?? Array.Empty<TexturePlatformChanges>())
            {
                if (platform == null || string.IsNullOrWhiteSpace(platform.platform) || !names.Add(platform.platform)) throw new ArgumentException("Explicit unique platform names are required.");
                if (!platform.setMaxSize && !platform.setFormat && !platform.setCompression && !platform.setCompressionQuality) throw new ArgumentException("No platform fields selected.");
                if (platform.setMaxSize) Size(platform.maxSize);
                if (platform.setFormat) Parse<TextureImporterFormat>(platform.format);
                if (platform.setCompression) Parse<TextureImporterCompression>(platform.compression);
                if (platform.setCompressionQuality && (platform.compressionQuality < 0 || platform.compressionQuality > 100)) throw new ArgumentException("compressionQuality must be 0..100.");
            }
        }
        private static void Apply(AssetImporter importer, object parameters)
        {
            if (parameters is ModelImporterParameters model)
            {
                var value = (ModelImporter)importer;
                if (model.setReadWrite) value.isReadable = model.readWrite;
                if (model.setMaterialImportMode) value.materialImportMode = Parse<ModelImporterMaterialImportMode>(model.materialImportMode);
                if (model.setImportAnimation) value.importAnimation = model.importAnimation;
            }
            else if (parameters is TexturePlatformClearParameters clear)
            {
                foreach (string platform in clear.platforms) ((TextureImporter)importer).ClearPlatformTextureSettings(platform);
            }
            else
            {
                var request = (TextureImporterParameters)parameters;
                var value = (TextureImporter)importer;
                var change = request.changes;
                if (change.setMaxSize) value.maxTextureSize = change.maxSize;
                if (change.setCompression) value.textureCompression = Parse<TextureImporterCompression>(change.compression);
                if (change.setMipMap) value.mipmapEnabled = change.mipMap;
                if (change.setReadWrite) value.isReadable = change.readWrite;
                foreach (var platform in request.platforms ?? Array.Empty<TexturePlatformChanges>())
                {
                    var settings = value.GetPlatformTextureSettings(platform.platform);
                    settings.overridden = true;
                    if (platform.setMaxSize) settings.maxTextureSize = platform.maxSize;
                    if (platform.setFormat) settings.format = Parse<TextureImporterFormat>(platform.format);
                    if (platform.setCompression) settings.textureCompression = Parse<TextureImporterCompression>(platform.compression);
                    if (platform.setCompressionQuality) settings.compressionQuality = platform.compressionQuality;
                    value.SetPlatformTextureSettings(settings);
                }
            }
        }
        private static string SelectedValues(AssetImporter importer, object parameters, bool desired)
        {
            var parts = new List<string>();
            if (parameters is ModelImporterParameters model)
            {
                var value = (ModelImporter)importer;
                if (model.setReadWrite) parts.Add("readWrite=" + (desired ? model.readWrite : value.isReadable));
                if (model.setMaterialImportMode) parts.Add("materialImportMode=" + (desired ? model.materialImportMode : value.materialImportMode.ToString()));
                if (model.setImportAnimation) parts.Add("importAnimation=" + (desired ? model.importAnimation : value.importAnimation));
            }
            else if (parameters is TexturePlatformClearParameters clear)
                foreach (string platform in clear.platforms) parts.Add(platform + ".overridden=" + (!desired && ((TextureImporter)importer).GetPlatformTextureSettings(platform).overridden));
            else
            {
                var request = (TextureImporterParameters)parameters; var value = (TextureImporter)importer; var changes = request.changes;
                if (changes.setMaxSize) parts.Add("maxSize=" + (desired ? changes.maxSize : value.maxTextureSize));
                if (changes.setCompression) parts.Add("compression=" + (desired ? changes.compression : value.textureCompression.ToString()));
                if (changes.setMipMap) parts.Add("mipMap=" + (desired ? changes.mipMap : value.mipmapEnabled));
                if (changes.setReadWrite) parts.Add("readWrite=" + (desired ? changes.readWrite : value.isReadable));
                foreach (var platform in request.platforms ?? Array.Empty<TexturePlatformChanges>())
                {
                    var settings = value.GetPlatformTextureSettings(platform.platform);
                    parts.Add(platform.platform + ".overridden=" + (desired || settings.overridden));
                    if (platform.setMaxSize) parts.Add(platform.platform + ".maxSize=" + (desired ? platform.maxSize : settings.maxTextureSize));
                    if (platform.setFormat) parts.Add(platform.platform + ".format=" + (desired ? platform.format : settings.format.ToString()));
                    if (platform.setCompression) parts.Add(platform.platform + ".compression=" + (desired ? platform.compression : settings.textureCompression.ToString()));
                    if (platform.setCompressionQuality) parts.Add(platform.platform + ".quality=" + (desired ? platform.compressionQuality : settings.compressionQuality));
                }
            }
            return string.Join("\n", parts);
        }
        private static string UnselectedValues(AssetImporter importer, object parameters)
        {
            // Capture all serializable importer state after the explicit field assignment. Normal import
            // verification may not silently change other settings or other platform overrides.
            string json = EditorJsonUtility.ToJson(importer);
            if (!(parameters is ModelImporterParameters)) return json;
            // The used-ID table describes generated outputs, not settings. Verify its exact ID delta
            // against actual subasset changes below; retain every other serialized importer field.
            var root = JsonTree(json);
            var table = root.Element("ModelImporter")?.Element("m_UsedFileIDs");
            if (table == null) throw new InvalidOperationException("model_output_identity_table_missing");
            table.Remove();
            using var stream = new MemoryStream();
            using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, false)) root.WriteTo(writer);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        internal static string VerifyModelOutputIdentities(ModelImporterParameters parameters, string beforeJson, string afterJson, string[] before, string[] after)
        {
            bool Allowed(string identity) => parameters.setMaterialImportMode && identity.EndsWith(":UnityEngine.Material", StringComparison.Ordinal) ||
                parameters.setImportAnimation && identity.EndsWith(":UnityEngine.AnimationClip", StringComparison.Ordinal);
            string[] removed = before.Except(after, StringComparer.Ordinal).ToArray(), added = after.Except(before, StringComparer.Ordinal).ToArray();
            if (removed.Concat(added).Any(identity => !Allowed(identity)))
                throw new InvalidOperationException("verification_failed: undeclared_model_output_identity_change; removed=" + string.Join(",", removed) + "; added=" + string.Join(",", added));
            string[] beforeIds = UsedFileIds(beforeJson), afterIds = UsedFileIds(afterJson);
            string[] removedIds = beforeIds.Except(afterIds, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            string[] addedIds = afterIds.Except(beforeIds, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            string[] expectedRemoved = removed.Select(LocalId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            string[] expectedAdded = added.Select(LocalId).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            if (!removedIds.SequenceEqual(expectedRemoved) || !addedIds.SequenceEqual(expectedAdded))
                throw new InvalidOperationException("verification_failed: model_output_identity_table_delta; removed=" + string.Join(",", removedIds) +
                    " expected=" + string.Join(",", expectedRemoved) + "; added=" + string.Join(",", addedIds) + " expected=" + string.Join(",", expectedAdded));
            return "; model_used_file_ids_before=" + string.Join(",", beforeIds) + "; model_used_file_ids_after=" + string.Join(",", afterIds);
        }
        private static string LocalId(string identity)
        {
            var parts = identity.Split(':');
            if (parts.Length != 3 || parts[0].Length != 32 || !long.TryParse(parts[1], System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out _)) throw new InvalidOperationException("model_output_identity_invalid: " + identity);
            return parts[1];
        }
        private static string[] UsedFileIds(string json)
        {
            var table = JsonTree(json).Element("ModelImporter")?.Element("m_UsedFileIDs");
            if (table == null || (string)table.Attribute("type") != "array") throw new InvalidOperationException("model_output_identity_table_missing");
            string[] ids = table.Elements().Select(item => item.Value).ToArray();
            if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length || ids.Any(id => !long.TryParse(id, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out _))) throw new InvalidOperationException("model_output_identity_table_invalid");
            return ids;
        }
        private static XElement JsonTree(string json)
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            return XElement.Load(reader);
        }
        private static string FirstLineDifference(string expected, string actual)
        {
            var a = expected.Split('\n'); var b = actual.Split('\n');
            for (int i = 0; i < Math.Max(a.Length, b.Length); i++)
                if (i >= a.Length || i >= b.Length || a[i] != b[i]) return "line[" + i + "] expected=" + Short(i < a.Length ? a[i] : "<missing>") + " actual=" + Short(i < b.Length ? b[i] : "<missing>");
            return "representation differs";
        }
        private static string FirstJsonDifference(string expected, string actual)
        {
            using var a = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(expected), XmlDictionaryReaderQuotas.Max);
            using var b = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(actual), XmlDictionaryReaderQuotas.Max);
            return Difference(XElement.Load(a), XElement.Load(b), "importer") ?? "JSON representation differs";
        }
        private static string Difference(XElement expected, XElement actual, string path)
        {
            string a = (string)expected.Attribute("type"), b = (string)actual.Attribute("type");
            if (a != b) return path + " type expected=" + a + " actual=" + b;
            if (a == "object")
            {
                foreach (var field in expected.Elements())
                {
                    var other = actual.Elements().FirstOrDefault(e => e.Name == field.Name);
                    if (other == null) return path + "." + field.Name.LocalName + " missing after import";
                    string change = Difference(field, other, path + "." + field.Name.LocalName); if (change != null) return change;
                }
                var extra = actual.Elements().FirstOrDefault(e => !expected.Elements().Any(p => p.Name == e.Name));
                return extra == null ? null : path + "." + extra.Name.LocalName + " added after import";
            }
            if (a == "array")
            {
                var itemsA = expected.Elements().ToArray(); var itemsB = actual.Elements().ToArray();
                if (itemsA.Length != itemsB.Length) return path + ".length expected=" + itemsA.Length + " actual=" + itemsB.Length;
                for (int i = 0; i < itemsA.Length; i++) { string change = Difference(itemsA[i], itemsB[i], path + "[" + i + "]"); if (change != null) return change; }
                return null;
            }
            return expected.Value == actual.Value ? null : path + " expected=" + Short(expected.Value) + " actual=" + Short(actual.Value);
        }
        private static string Short(string value) => value.Length <= 240 ? value : value.Substring(0, 240) + "…";
        private static string[] Subassets(string path) => AssetDatabase.LoadAllAssetsAtPath(path).Where(value => value != null)
            .Select(value => AssetOperationAssets.ReferenceKey(value) + ":" + value.GetType().FullName).OrderBy(value => value, StringComparer.Ordinal).ToArray();
    }
}
