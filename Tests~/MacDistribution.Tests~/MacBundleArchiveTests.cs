using System.Text;
using Newtonsoft.Json.Linq;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests;

[TestFixture]
public sealed class MacBundleArchiveTests
{
    private static MonotonicProbeBudget Budget() => MonotonicProbeBudget.FromDeadline(MonotonicProbeBudget.NowMilliseconds + 15000);

    [Test]
    public void ReadMetadataValidatesArchiveWithoutCreatingInstallation()
    {
        using var input = new BundleFixture(links: true);
        input.Write();
        var before = Directory.GetFileSystemEntries(input.DirectoryPath);
        var metadata = UPilotMacServerBundle.ReadMetadata(input.ArchivePath, Budget());
        Assert.That(metadata.architecture, Is.EqualTo((string)input.Metadata["architecture"]));
        Assert.That(metadata.archiveSha256, Is.EqualTo(BundleFixture.HashFile(input.ArchivePath)));
        Assert.That(Directory.GetFileSystemEntries(input.DirectoryPath), Is.EquivalentTo(before));
        Assert.That(Directory.Exists(input.CachePath), Is.False);
    }

    [TestCase("../outside")]
    [TestCase("/absolute")]
    [TestCase("C:/drive")]
    [TestCase("_internal\\outside")]
    [TestCase("_internal//outside")]
    [TestCase("_internal/./outside")]
    public void RejectsUnsafeInventoryPaths(string path)
    {
        using var input = new BundleFixture();
        input.Add(path, "file", 420, Encoding.UTF8.GetBytes("bad"));
        Reject(input);
    }

    [TestCase("case")]
    [TestCase("unicode")]
    [TestCase("duplicate")]
    public void RejectsInventoryPathCollisions(string collision)
    {
        using var input = new BundleFixture();
        var first = collision == "unicode" ? "caf\u00e9" : "duplicate";
        var second = collision == "unicode" ? "cafe\u0301" : collision == "case" ? "DUPLICATE" : first;
        input.Add(first, "file", 420, new byte[] { 1 });
        input.Add(second, "file", 420, new byte[] { 2 });
        Reject(input);
    }

    [TestCase("hash")]
    [TestCase("size")]
    [TestCase("mode")]
    [TestCase("worker-not-executable")]
    [TestCase("parent-missing")]
    [TestCase("parent-file")]
    [TestCase("type")]
    public void RejectsInventoryContentAndShapeMismatch(string problem)
    {
        using var input = new BundleFixture();
        var data = (JObject)input.Inventory[2];
        switch (problem)
        {
            case "hash": data["sha256"] = new string('0', 64); break;
            case "size": data["sizeBytes"] = 999; break;
            case "mode": data["mode"] = 4095; break;
            case "worker-not-executable": input.Inventory[0]["mode"] = 420; break;
            case "parent-missing": input.Inventory.RemoveAt(1); break;
            case "parent-file": input.Add("upilot-mcp-server/child", "file", 420, new byte[] { 1 }); break;
            case "type": data["type"] = "socket"; break;
        }
        Reject(input);
    }

    [TestCase("extra")]
    [TestCase("missing")]
    [TestCase("duplicate")]
    [TestCase("type")]
    [TestCase("bytes")]
    [TestCase("traversal")]
    public void RejectsArchiveMembersNotExactlyMatchingInventory(string problem)
    {
        using var input = new BundleFixture();
        input.Write(entries =>
        {
            var dataIndex = entries.FindIndex(x => x.Name.EndsWith("/data.txt", StringComparison.Ordinal));
            switch (problem)
            {
                case "extra": entries.Add(new BundleFixture.Member(BundleFixture.RootName + "/extra", "file", 420, new byte[] { 1 })); break;
                case "missing": entries.RemoveAt(dataIndex); break;
                case "duplicate": entries.Add(entries[dataIndex]); break;
                case "type": entries[dataIndex] = entries[dataIndex] with { Type = "symlink" }; break;
                case "bytes": entries[dataIndex] = entries[dataIndex] with { Bytes = new byte[] { 9 } }; break;
                case "traversal": entries.Add(new BundleFixture.Member(BundleFixture.RootName + "/../../outside", "file", 420, new byte[] { 1 })); break;
            }
        });
        AssertRejected(input);
    }

    [TestCase("/usr/lib/external")]
    [TestCase("../../outside")]
    [TestCase("missing")]
    [TestCase("link")]
    [TestCase("data.txt/child")]
    public void RejectsUnsafeDanglingCyclicAndFileTraversingLinks(string target)
    {
        using var input = new BundleFixture();
        input.Add("_internal/link", "symlink", 511, Encoding.UTF8.GetBytes(target));
        Reject(input);
    }

    [Test]
    public void RejectsEscapeAfterFollowingDirectoryLinkThenParent()
    {
        using var input = new BundleFixture();
        input.Add("A", "directory", 493, Array.Empty<byte>());
        input.Add("A/deep", "directory", 493, Array.Empty<byte>());
        input.Add("A/outside", "file", 420, new byte[] { 1 });
        input.Add("B", "directory", 493, Array.Empty<byte>());
        input.Add("A/deep/jump", "symlink", 511, Encoding.UTF8.GetBytes("../../B"));
        // Lexical normalization would leave A/outside inside the root. POSIX
        // follows jump to B first, so the second '..' actually escapes the root.
        input.Add("escape", "symlink", 511, Encoding.UTF8.GetBytes("A/deep/jump/../../outside"));
        Reject(input);
    }

    [Test]
    public void RejectsDuplicateJsonKeysInsteadOfAcceptingLastValue()
    {
        using var input = new BundleFixture();
        input.Write(rawMetadata: input.Metadata.ToString().Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99, \"schemaVersion\": 1"));
        AssertRejected(input);
    }

    [Test]
    public void ExpiredOriginalBudgetCannotReadOrCreateCache()
    {
        using var input = new BundleFixture();
        input.Write();
        long now = 100;
        var budget = MonotonicProbeBudget.FromDeadline(100, () => now);
        Assert.Throws<TimeoutException>(() => UPilotMacServerBundle.ReadMetadata(input.ArchivePath, budget));
        Assert.That(budget.DeadlineMs, Is.EqualTo(100));
        Assert.That(Directory.Exists(input.CachePath), Is.False);
    }

    private static void Reject(BundleFixture input) { input.Write(); AssertRejected(input); }
    private static void AssertRejected(BundleFixture input)
    {
        Assert.Throws<InvalidDataException>(() => UPilotMacServerBundle.ReadMetadata(input.ArchivePath, Budget()));
        Assert.That(Directory.Exists(input.CachePath), Is.False);
    }
}
