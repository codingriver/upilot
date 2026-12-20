using System.Buffers.Binary;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests;

[TestFixture]
public sealed class MacBundleZipLayoutTests
{
    [TestCase("central-extra")]
    [TestCase("central-comment")]
    [TestCase("eocd-comment")]
    [TestCase("local-unknown-extra")]
    [TestCase("local-unnecessary-zip64")]
    [TestCase("local-zip64-trailing-field")]
    public void RejectsMetadataOutsideBoundedWriterSubset(string kind)
    {
        using var input = new BundleFixture();
        input.Write();
        var bytes = File.ReadAllBytes(input.ArchivePath);
        switch (kind)
        {
            case "central-extra": bytes = AddCentralMetadata(bytes, comment: false); break;
            case "central-comment": bytes = AddCentralMetadata(bytes, comment: true); break;
            case "eocd-comment":
                Put16(bytes, bytes.Length - 2, 4);
                bytes = Insert(bytes, bytes.Length, new byte[] { 1, 2, 3, 4 });
                break;
            case "local-unknown-extra": bytes = AddLocalExtra(bytes, new byte[] { 0x99, 0x99, 0, 0 }, forceZip64: false); break;
            case "local-unnecessary-zip64": bytes = AddLocalExtra(bytes, Zip64Extra(bytes), forceZip64: false); break;
            case "local-zip64-trailing-field":
                var extra = Zip64Extra(bytes).Concat(new byte[] { 1, 2, 3, 4 }).ToArray();
                Put16(extra, 2, 20);
                bytes = AddLocalExtra(bytes, extra, forceZip64: true);
                break;
        }
        File.WriteAllBytes(input.ArchivePath, bytes);
        Assert.Throws<InvalidDataException>(() => UPilotMacServerBundle.ReadMetadata(input.ArchivePath, Budget()));
    }

    [Test]
    public void AcceptsExactPythonForceZip64LocalHeaderAndPreservesPayloadIdentity()
    {
        using var input = new BundleFixture();
        input.Write();
        var before = UPilotMacServerBundle.ReadMetadata(input.ArchivePath, Budget());
        var bytes = File.ReadAllBytes(input.ArchivePath);
        // Python ZipFile.open(..., force_zip64=True) uses two 0xffffffff local
        // size fields and one 20-byte local ZIP64 extra; the central sizes stay
        // ordinary 32-bit values for the bounded candidate payload.
        File.WriteAllBytes(input.ArchivePath, AddLocalExtra(bytes, Zip64Extra(bytes), forceZip64: true));
        var actual = UPilotMacServerBundle.ReadMetadata(input.ArchivePath, Budget());
        Assert.That(actual.rawJson, Is.EqualTo(before.rawJson));
        Assert.That(actual.archiveSha256, Is.EqualTo(BundleFixture.HashFile(input.ArchivePath)));
        Assert.That(actual.archiveSha256, Is.Not.EqualTo(before.archiveSha256));
    }

    private static MonotonicProbeBudget Budget() => MonotonicProbeBudget.FromDeadline(MonotonicProbeBudget.NowMilliseconds + 15000);

    // These helpers only construct deliberately different ZIP input records.
    // Offsets and lengths remain consistent so tests exercise the metadata
    // policy, rather than incidentally failing a directory-bound check.
    private static (int End, int Directory, int Last) Layout(byte[] bytes)
    {
        int end = bytes.Length - 22;
        Assert.That(Get32(bytes, end), Is.EqualTo(0x06054b50u));
        Assert.That(Get16(bytes, end + 20), Is.Zero);
        int directory = checked((int)Get32(bytes, end + 16));
        int entry = directory, last = -1;
        for (int i = 0; i < Get16(bytes, end + 10); i++)
        {
            Assert.That(Get32(bytes, entry), Is.EqualTo(0x02014b50u));
            last = entry;
            entry += 46 + Get16(bytes, entry + 28) + Get16(bytes, entry + 30) + Get16(bytes, entry + 32);
        }
        Assert.That(entry, Is.EqualTo(end));
        return (end, directory, last);
    }

    private static byte[] AddCentralMetadata(byte[] original, bool comment)
    {
        var bytes = (byte[])original.Clone();
        var layout = Layout(bytes);
        int field = layout.Last + (comment ? 32 : 30);
        Assert.That(Get16(bytes, field), Is.Zero);
        Put16(bytes, field, 4);
        var insertAt = layout.Last + 46 + Get16(bytes, layout.Last + 28);
        bytes = Insert(bytes, insertAt, new byte[] { 0x99, 0x99, 0, 0 });
        Put32(bytes, layout.End + 4 + 12, Get32(original, layout.End + 12) + 4);
        return bytes;
    }

    private static byte[] Zip64Extra(byte[] bytes)
    {
        var layout = Layout(bytes);
        var extra = new byte[20];
        Put16(extra, 0, 1);
        Put16(extra, 2, 16);
        BinaryPrimitives.WriteUInt64LittleEndian(extra.AsSpan(4, 8), Get32(bytes, layout.Last + 24));
        BinaryPrimitives.WriteUInt64LittleEndian(extra.AsSpan(12, 8), Get32(bytes, layout.Last + 20));
        return extra;
    }

    private static byte[] AddLocalExtra(byte[] original, byte[] extra, bool forceZip64)
    {
        var bytes = (byte[])original.Clone();
        var layout = Layout(bytes);
        int local = checked((int)Get32(bytes, layout.Last + 42));
        Assert.That(Get32(bytes, local), Is.EqualTo(0x04034b50u));
        Assert.That(Get16(bytes, local + 28), Is.Zero);
        Put16(bytes, local + 28, checked((ushort)extra.Length));
        if (forceZip64)
        {
            Put16(bytes, local + 4, 45);
            Put16(bytes, layout.Last + 6, 45);
            Put32(bytes, local + 18, uint.MaxValue);
            Put32(bytes, local + 22, uint.MaxValue);
        }
        bytes = Insert(bytes, local + 30 + Get16(bytes, local + 26), extra);
        Put32(bytes, layout.End + extra.Length + 16, checked((uint)(layout.Directory + extra.Length)));
        return bytes;
    }

    private static byte[] Insert(byte[] original, int offset, byte[] extra)
    {
        var result = new byte[original.Length + extra.Length];
        Array.Copy(original, 0, result, 0, offset);
        Array.Copy(extra, 0, result, offset, extra.Length);
        Array.Copy(original, offset, result, offset + extra.Length, original.Length - offset);
        return result;
    }
    private static ushort Get16(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2));
    private static uint Get32(byte[] bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4));
    private static void Put16(byte[] bytes, int offset, ushort value) => BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset, 2), value);
    private static void Put32(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset, 4), value);
}
