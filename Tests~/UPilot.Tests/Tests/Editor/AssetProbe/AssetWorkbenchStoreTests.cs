// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Codingriver.AssetProbe.Editor;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class AssetWorkbenchStoreTests
    {
        private string _saved;
        private int _writes;
        private AssetWorkbenchStore Create(int favorites = 200, int recent = 50) =>
            new AssetWorkbenchStore(() => _saved, value => { _saved = value; _writes++; }, favorites, recent);

        [SetUp] public void SetUp() { _saved = string.Empty; _writes = 0; }

        private static AssetWorkbenchEntry Entry(int id, long localId = 1) => new AssetWorkbenchEntry
        { guid = id.ToString("x32"), localFileId = localId, name = "Asset " + id, path = "Assets/missing-" + id + ".asset", group = "" };

        private static void ExpectFailure(string rootMessage, Action action, string operation = "保存资源工作台偏好失败")
        {
            string capturedStack = null;
            int matchingErrors = 0;
            var expected = new Regex("^" + Regex.Escape(rootMessage) + "(?:\\r?\\n|$)");
            Application.LogCallback capture = (condition, stack, type) =>
            {
                if (type != LogType.Exception || !expected.IsMatch(condition)) return;
                matchingErrors++; capturedStack = stack;
            };
            LogAssert.Expect(LogType.Exception, expected);
            Application.logMessageReceived += capture;
            try { action(); }
            finally { Application.logMessageReceived -= capture; }
            Assert.That(matchingErrors, Is.EqualTo(1), "Exactly one expected root exception must reach the Console sink.");
            StringAssert.Contains("[AssetProbe] " + operation, capturedStack);
            StringAssert.Contains("EditorPrefs/Workbench.Entries", capturedStack);
            StringAssert.Contains("AssetWorkbenchStore", capturedStack);
        }

        [Test]
        public void FavoritesAndGroupsRoundTripWithoutResolvingMissingAssets()
        {
            var store = Create();
            store.AddFavorite(Entry(1), "  Art  ");
            store.AddFavorite(Entry(1), "Other");
            store.AddFavorite(Entry(1, 2), "Subassets");
            store.SetGroup(Entry(1).Id, "  Common  ");
            var loaded = Create();
            Assert.That(loaded.Favorites.Count, Is.EqualTo(2));
            Assert.That(loaded.Favorites[0].group, Is.EqualTo("Common"));
            Assert.That(loaded.Favorites[1].localFileId, Is.EqualTo(2));
            Assert.That(loaded.IsFavorite(Entry(1)), Is.True);
            loaded.RemoveFavorite(Entry(1).Id);
            Assert.That(Create().Favorites.Single().localFileId, Is.EqualTo(2));
        }

        [Test]
        public void InputAndReturnedEntriesCannotMutateStore()
        {
            var store = Create(); var source = Entry(1);
            store.AddFavorite(source, "Group"); source.name = "Changed"; source.guid = Entry(2).guid;
            AssetWorkbenchEntry returned = store.Favorites[0]; returned.group = "Changed";
            Assert.That(store.Favorites[0].guid, Is.EqualTo(Entry(1).guid));
            Assert.That(store.Favorites[0].name, Is.EqualTo("Asset 1"));
            Assert.That(store.Favorites[0].group, Is.EqualTo("Group"));
        }

        [Test]
        public void RecentIsBoundedAndDeduplicatedWithNoWriteForUnchangedHead()
        {
            var store = Create(recent: 2);
            store.RecordRecent(Entry(1)); store.RecordRecent(Entry(2)); store.RecordRecent(Entry(1));
            Assert.That(store.Recent.Select(entry => entry.Id), Is.EqualTo(new[] { Entry(1).Id, Entry(2).Id }));
            int writes = _writes; store.RecordRecent(Entry(1)); Assert.That(_writes, Is.EqualTo(writes));
            store.RecordRecent(Entry(3));
            Assert.That(store.Recent.Select(entry => entry.Id), Is.EqualTo(new[] { Entry(3).Id, Entry(1).Id }));
            store.ClearRecent(); Assert.That(Create().Recent, Is.Empty);
        }

        [Test]
        public void FavoriteLimitRejectsNewEntryWithoutEvictingExistingFavorite()
        {
            var store = Create(favorites: 1); store.AddFavorite(Entry(1)); string before = _saved;
            ExpectFailure("InvalidOperationException: 收藏数量已达上限，请先移除部分收藏。", () => store.AddFavorite(Entry(2)));
            Assert.That(store.Favorites.Single().Id, Is.EqualTo(Entry(1).Id));
            Assert.That(_saved, Is.EqualTo(before));
        }

        [TestCase("not-json", "资源工作台偏好必须是 JSON 对象。")]
        [TestCase("{}", "资源工作台字段 version 必须存在一次且为 number。")]
        [TestCase("{\"version\":2,\"favorites\":[],\"recent\":[]}", "资源工作台偏好版本不受支持。")]
        [TestCase("{\"version\":\"1\",\"favorites\":[],\"recent\":[]}", "资源工作台字段 version 必须存在一次且为 number。")]
        [TestCase("{\"version\":1,\"favorites\":null,\"recent\":[]}", "资源工作台字段 favorites 必须存在一次且为 array。")]
        [TestCase("{\"version\":1,\"favorites\":{},\"recent\":[]}", "资源工作台字段 favorites 必须存在一次且为 array。")]
        [TestCase("{\"version\":1,\"recent\":[]}", "资源工作台字段 favorites 必须存在一次且为 array。")]
        [TestCase("{\"version\":1,\"favorites\":[]}", "资源工作台字段 recent 必须存在一次且为 array。")]
        [TestCase("{\"version\":1,\"favorites\":[],\"recent\":null}", "资源工作台字段 recent 必须存在一次且为 array。")]
        [TestCase("{\"version\":1,\"favorites\":[],\"recent\":\"bad\"}", "资源工作台字段 recent 必须存在一次且为 array。")]
        [TestCase("{\"version\":1,\"version\":1,\"favorites\":[],\"recent\":[]}", "资源工作台字段 version 必须存在一次且为 number。")]
        [TestCase("{\"version\":1,\"favorites\":[],\"recent\":[],\"future\":true}", "资源工作台偏好包含未知字段，当前版本不能覆盖。")]
        public void BadStoredDataIsNeverAutomaticallyOverwritten(string bad, string rootError)
        {
            _saved = bad; AssetWorkbenchStore store = null;
            ExpectFailure("FormatException: " + rootError, () => store = Create(), "读取资源工作台偏好失败");
            store.AddFavorite(Entry(1)); store.ClearRecent();
            Assert.That(store.CanWrite, Is.False); Assert.That(store.LastError, Is.Not.Empty);
            Assert.That(_writes, Is.Zero); Assert.That(_saved, Is.EqualTo(bad));
            _saved = string.Empty; store.Reload(); store.AddFavorite(Entry(1));
            Assert.That(store.CanWrite, Is.True); Assert.That(store.Favorites.Count, Is.EqualTo(1));
        }

        [Test]
        public void CorruptionAfterLoadBlocksWriteAndPreservesPreviousView()
        {
            var store = Create(); store.AddFavorite(Entry(1)); int writes = _writes;
            _saved = "broken";
            ExpectFailure("FormatException: 资源工作台偏好必须是 JSON 对象。", () => store.AddFavorite(Entry(2)));
            Assert.That(store.CanWrite, Is.False); Assert.That(_writes, Is.EqualTo(writes));
            Assert.That(_saved, Is.EqualTo("broken")); Assert.That(store.Favorites.Single().Id, Is.EqualTo(Entry(1).Id));
        }

        [Test]
        public void WriteFailureKeepsOldBaselineAndExplicitRetryCanSucceed()
        {
            bool fail = false;
            var store = new AssetWorkbenchStore(() => _saved, value =>
            { if (fail) throw new IOException("fixture write failure"); _saved = value; });
            store.AddFavorite(Entry(1)); fail = true;
            ExpectFailure("IOException: fixture write failure", () => store.AddFavorite(Entry(2)));
            Assert.That(store.Favorites.Count, Is.EqualTo(1)); Assert.That(store.LastError, Is.Not.Empty);
            fail = false; store.AddFavorite(Entry(2));
            Assert.That(store.Favorites.Count, Is.EqualTo(2)); Assert.That(store.LastError, Is.Empty);
        }

        [Test]
        public void ReadbackMismatchDoesNotAdvanceMemoryEvenIfWriteHadEffect()
        {
            bool mismatch = false;
            var store = new AssetWorkbenchStore(() => mismatch ? string.Empty : _saved, value =>
            { _saved = value; mismatch = true; });
            ExpectFailure("InvalidOperationException: 保存后的资源工作台偏好读回不匹配。", () => store.AddFavorite(Entry(1)));
            Assert.That(_saved, Is.Not.Empty); Assert.That(store.Favorites, Is.Empty);
            mismatch = false; store.Reload();
            Assert.That(store.Favorites.Count, Is.EqualTo(1)); Assert.That(store.LastError, Is.Empty);
        }

        [Test]
        public void ReadFailurePreservesMemoryAndDoesNotWrite()
        {
            bool fail = false;
            var store = new AssetWorkbenchStore(() => fail ? throw new IOException("fixture read failure") : _saved,
                value => { _saved = value; _writes++; });
            store.AddFavorite(Entry(1)); fail = true;
            ExpectFailure("IOException: fixture read failure", store.Reload, "读取资源工作台偏好失败");
            Assert.That(store.Favorites.Count, Is.EqualTo(1)); Assert.That(store.CanWrite, Is.False);
            Assert.That(_writes, Is.EqualTo(1));
        }

        [TestCase("null", "资源工作台记录必须是 JSON 对象。")]
        [TestCase("{}", "资源工作台字段 guid 必须存在一次且为 string。")]
        [TestCase("{\"guid\":null}", "资源工作台字段 guid 必须存在一次且为 string。")]
        [TestCase("{\"guid\":\"00000000000000000000000000000001\"}", "资源工作台字段 localFileId 必须存在一次且为 number。")]
        [TestCase("{\"guid\":\"00000000000000000000000000000001\",\"localFileId\":\"1\"}", "资源工作台字段 localFileId 必须存在一次且为 number。")]
        [TestCase("{\"guid\":\"00000000000000000000000000000001\",\"localFileId\":1.5}", "资源工作台字段 localFileId 必须是 Int64 整数。")]
        [TestCase("{\"guid\":\"00000000000000000000000000000001\",\"localFileId\":9223372036854775808}", "资源工作台字段 localFileId 必须是 Int64 整数。")]
        [TestCase("{\"guid\":\"00000000000000000000000000000001\",\"localFileId\":1,\"name\":false}", "资源工作台字段 name 必须存在一次且为 string。")]
        [TestCase("{\"guid\":\"00000000000000000000000000000001\",\"localFileId\":1,\"name\":\"x\",\"path\":[]}", "资源工作台字段 path 必须存在一次且为 string。")]
        [TestCase("{\"guid\":\"00000000000000000000000000000001\",\"localFileId\":1,\"name\":\"x\",\"path\":\"Assets/x.asset\",\"group\":null}", "资源工作台字段 group 必须存在一次且为 string。")]
        public void InvalidEntrySchemaCannotBeNormalizedAndOverwritten(string entryJson, string rootError)
        {
            var store = Create(); store.AddFavorite(Entry(7)); int writes = _writes;
            string bad = "{\"version\":1,\"favorites\":[" + entryJson + "],\"recent\":[]}";
            _saved = bad;
            ExpectFailure("FormatException: " + rootError, store.Reload, "读取资源工作台偏好失败");
            store.AddFavorite(Entry(1));
            Assert.That(store.CanWrite, Is.False); Assert.That(_writes, Is.EqualTo(writes));
            Assert.That(_saved, Is.EqualTo(bad));
            Assert.That(store.Favorites.Single().Id, Is.EqualTo(Entry(7).Id));
        }

        [Test]
        public void MalformedJsonPreservesFrameworkParserExceptionAndOperationContext()
        {
            const string malformed = "{\"version\":1,\"favorites\":[},\"recent\":[]}";
            XmlException parserError = null;
            // Derive the exact framework message on this Editor runtime, without logging it or
            // replacing its exception. Production must expose that same root plus its own context.
            try
            {
                using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(malformed), XmlDictionaryReaderQuotas.Max);
                XElement.Load(reader);
            }
            catch (XmlException error) { parserError = error; }
            Assert.That(parserError, Is.Not.Null, "The fixture must exercise the framework JSON syntax failure.");
            _saved = malformed; AssetWorkbenchStore store = null;
            ExpectFailure("XmlException: " + parserError.Message, () => store = Create(), "读取资源工作台偏好失败");
            Assert.That(store.CanWrite, Is.False); Assert.That(_writes, Is.Zero); Assert.That(_saved, Is.EqualTo(malformed));
        }
    }
}
