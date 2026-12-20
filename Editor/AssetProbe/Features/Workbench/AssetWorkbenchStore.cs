// SPDX-License-Identifier: MIT
using PackageDiagnostics = CodingRiver.UPilot.PackageDiagnostics;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>Per-project, per-OS-user bookmarks. No asset scan and no automatic repair of stored data.</summary>
    internal sealed class AssetWorkbenchStore
    {
        [Serializable]
        private sealed class Document
        {
            public int version;
            public List<AssetWorkbenchEntry> favorites;
            public List<AssetWorkbenchEntry> recent;
        }

        private const int MaximumDocumentCharacters = 2 * 1024 * 1024;
        private static AssetWorkbenchStore s_shared;
        internal static AssetWorkbenchStore Shared => s_shared ?? (s_shared = new AssetWorkbenchStore(
            () => AuditEditorPrefs.GetString("Workbench", "Entries"),
            value => AuditEditorPrefs.SetString("Workbench", "Entries", value)));

        private readonly Func<string> _read;
        private readonly Action<string> _write;
        private readonly int _favoriteLimit, _recentLimit;
        private Document _document = Empty();
        internal event Action Changed;
        internal string LastError { get; private set; } = string.Empty;
        internal bool CanWrite { get; private set; }
        internal IReadOnlyList<AssetWorkbenchEntry> Favorites => Copy(_document.favorites).AsReadOnly();
        internal IReadOnlyList<AssetWorkbenchEntry> Recent => Copy(_document.recent).AsReadOnly();

        internal AssetWorkbenchStore(Func<string> read, Action<string> write, int favoriteLimit = 200, int recentLimit = 50)
        {
            _read = read ?? throw new ArgumentNullException(nameof(read));
            _write = write ?? throw new ArgumentNullException(nameof(write));
            if (favoriteLimit < 1 || favoriteLimit > 10000 || recentLimit < 1 || recentLimit > 10000)
                throw new ArgumentOutOfRangeException(nameof(favoriteLimit));
            _favoriteLimit = favoriteLimit; _recentLimit = recentLimit;
            Reload();
        }

        internal bool IsFavorite(AssetWorkbenchEntry entry) => entry != null && _document.favorites.Any(item => item.Id == entry.Id);

        internal void AddFavorite(AssetWorkbenchEntry entry, string group = "") => Change(document =>
        {
            ValidateEntry(entry);
            AssetWorkbenchEntry copy = entry.Copy(); copy.group = NormalizeGroup(group);
            int index = document.favorites.FindIndex(item => item.Id == copy.Id);
            if (index >= 0) document.favorites[index] = copy;
            else
            {
                if (document.favorites.Count >= _favoriteLimit) throw new InvalidOperationException("收藏数量已达上限，请先移除部分收藏。");
                document.favorites.Add(copy);
            }
        });

        internal void RemoveFavorite(string id) => Change(document => document.favorites.RemoveAll(item => item.Id == id));

        internal void SetGroup(string id, string group) => Change(document =>
        {
            string normalized = NormalizeGroup(group);
            AssetWorkbenchEntry entry = document.favorites.Find(item => item.Id == id);
            if (entry != null) entry.group = normalized;
        });

        internal void RecordRecent(AssetWorkbenchEntry entry) => Change(document =>
        {
            ValidateEntry(entry);
            AssetWorkbenchEntry copy = entry.Copy(); copy.group = string.Empty;
            document.recent.RemoveAll(item => item.Id == copy.Id);
            document.recent.Insert(0, copy);
            if (document.recent.Count > _recentLimit) document.recent.RemoveRange(_recentLimit, document.recent.Count - _recentLimit);
        });

        internal void ClearRecent() => Change(document => document.recent.Clear());

        internal void Reload()
        {
            try
            {
                Document loaded = Decode(_read());
                _document = loaded; CanWrite = true; LastError = string.Empty;
                NotifyChanged();
            }
            catch (Exception error)
            {
                CanWrite = false;
                Report("读取资源工作台偏好失败，原数据未修改；请修复后重新加载。", error);
            }
        }

        private void Change(Action<Document> mutation)
        {
            if (!CanWrite) return; // Reload owns the diagnostic; never repair or overwrite an unreadable document.
            bool readingExisting = true;
            try
            {
                Document candidate = Decode(_read());
                readingExisting = false;
                string before = JsonUtility.ToJson(candidate);
                mutation(candidate);
                string encoded = JsonUtility.ToJson(candidate);
                if (encoded == before)
                {
                    bool changed = encoded != JsonUtility.ToJson(_document) || LastError.Length != 0;
                    _document = candidate; LastError = string.Empty;
                    if (changed) NotifyChanged();
                    return;
                }
                if (encoded.Length > MaximumDocumentCharacters || Encoding.UTF8.GetByteCount(encoded) > MaximumDocumentCharacters)
                    throw new InvalidOperationException("资源工作台偏好超过存储预算。");
                _write(encoded);
                string actual = _read();
                if (!string.Equals(encoded, actual, StringComparison.Ordinal))
                    throw new InvalidOperationException("保存后的资源工作台偏好读回不匹配。");
                Document verified = Decode(actual);
                _document = verified; LastError = string.Empty;
                NotifyChanged();
            }
            catch (Exception error)
            {
                if (readingExisting) CanWrite = false;
                Report("保存资源工作台偏好失败，无法确认保存结果；当前列表保留原值。", error);
            }
        }

        private Document Decode(string value)
        {
            if (string.IsNullOrEmpty(value)) return Empty();
            if (value.Length > MaximumDocumentCharacters || Encoding.UTF8.GetByteCount(value) > MaximumDocumentCharacters)
                throw new FormatException("资源工作台偏好超过读取预算。");
            string trimmed = value.Trim();
            if (!trimmed.StartsWith("{", StringComparison.Ordinal) || !trimmed.EndsWith("}", StringComparison.Ordinal))
                throw new FormatException("资源工作台偏好必须是 JSON 对象。");
            // Unity's JsonUtility turns null/missing arrays into empty lists. Inspect the actual
            // JSON types with the same framework reader used by core settings/evidence instead.
            // This is a JSON reader, not an XML parser; XML entities/DTDs are never interpreted.
            var quotas = new XmlDictionaryReaderQuotas
            {
                MaxDepth = 32, MaxArrayLength = MaximumDocumentCharacters,
                MaxStringContentLength = MaximumDocumentCharacters, MaxNameTableCharCount = 16384,
                MaxBytesPerRead = 4096
            };
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(value), quotas);
            XElement root = XElement.Load(reader);
            while (reader.Read())
                if (reader.NodeType != XmlNodeType.Whitespace && reader.NodeType != XmlNodeType.SignificantWhitespace)
                    throw new FormatException("资源工作台偏好只能包含一个 JSON 对象。");
            if ((string)root.Attribute("type") != "object")
                throw new FormatException("资源工作台偏好必须是 JSON 对象。");
            RequireKnownFields(root, "version", "favorites", "recent");
            XElement version = RequireField(root, "version", "number");
            if (version.Value != "1") throw new FormatException("资源工作台偏好版本不受支持。");
            Document decoded = new Document
            {
                version = 1,
                favorites = DecodeEntries(RequireField(root, "favorites", "array"), _favoriteLimit),
                recent = DecodeEntries(RequireField(root, "recent", "array"), _recentLimit)
            };
            ValidateList(decoded.favorites, _favoriteLimit); ValidateList(decoded.recent, _recentLimit);
            return new Document { version = 1, favorites = Copy(decoded.favorites), recent = Copy(decoded.recent) };
        }

        private static List<AssetWorkbenchEntry> DecodeEntries(XElement array, int limit)
        {
            var entries = new List<AssetWorkbenchEntry>();
            foreach (XElement item in array.Elements())
            {
                if (entries.Count >= limit) throw new FormatException("资源工作台记录数量超过上限。");
                if (item.Name.LocalName != "item" || (string)item.Attribute("type") != "object")
                    throw new FormatException("资源工作台记录必须是 JSON 对象。");
                RequireKnownFields(item, "guid", "localFileId", "name", "path", "group");
                string guid = RequireField(item, "guid", "string").Value;
                XElement localId = RequireField(item, "localFileId", "number");
                if (!long.TryParse(localId.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long parsedId))
                    throw new FormatException("资源工作台字段 localFileId 必须是 Int64 整数。");
                entries.Add(new AssetWorkbenchEntry
                {
                    guid = guid, localFileId = parsedId,
                    name = RequireField(item, "name", "string").Value,
                    path = RequireField(item, "path", "string").Value,
                    group = RequireField(item, "group", "string").Value
                });
            }
            return entries;
        }

        private static XElement RequireField(XElement owner, string name, string type)
        {
            XElement[] matches = owner.Elements(name).ToArray();
            if (matches.Length != 1 || (string)matches[0].Attribute("type") != type)
                throw new FormatException("资源工作台字段 " + name + " 必须存在一次且为 " + type + "。");
            return matches[0];
        }

        private static void RequireKnownFields(XElement owner, params string[] names)
        {
            // Do not erase a newer/unrecognized schema during a write using this version.
            if (owner.Elements().Any(element => !names.Contains(element.Name.LocalName, StringComparer.Ordinal)))
                throw new FormatException("资源工作台偏好包含未知字段，当前版本不能覆盖。");
        }

        private static void ValidateList(List<AssetWorkbenchEntry> entries, int limit)
        {
            if (entries.Count > limit) throw new FormatException("资源工作台记录数量超过上限。");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (AssetWorkbenchEntry entry in entries)
            {
                ValidateEntry(entry);
                if (!seen.Add(entry.Id)) throw new FormatException("资源工作台包含重复的资产身份。");
            }
        }

        private static void ValidateEntry(AssetWorkbenchEntry entry)
        {
            if (entry == null || !AssetWorkbenchIdentity.IsGuid(entry.guid) ||
                (entry.name?.Length ?? 0) > 4096 || (entry.path?.Length ?? 0) > 4096 || (entry.group?.Length ?? 0) > 128)
                throw new FormatException("资源工作台资产身份或显示字段无效。");
            // Cached paths may be stale. Existence is deliberately not a persistence validation rule.
        }

        private static string NormalizeGroup(string group)
        {
            string result = (group ?? string.Empty).Trim();
            if (result.Length > 128) throw new ArgumentException("收藏分组名称最多 128 个字符。", nameof(group));
            return result;
        }

        private void Report(string message, Exception error)
        {
            LastError = message;
            PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException("[AssetProbe] " + message + " 存储：项目隔离的 EditorPrefs/Workbench.Entries。", error));
            NotifyChanged();
        }

        private void NotifyChanged()
        {
            if (Changed == null) return;
            foreach (Action callback in Changed.GetInvocationList())
                try { callback(); }
                catch (Exception error) { PackageDiagnostics.LogException("AssetProbe", new InvalidOperationException("[AssetProbe] 刷新资源工作台视图失败。", error)); }
        }

        private static List<AssetWorkbenchEntry> Copy(List<AssetWorkbenchEntry> entries) => entries.Select(entry => entry.Copy()).ToList();
        private static Document Empty() => new Document { version = 1, favorites = new List<AssetWorkbenchEntry>(), recent = new List<AssetWorkbenchEntry>() };
    }
}
