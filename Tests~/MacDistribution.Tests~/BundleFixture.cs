using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace CodingRiver.UPilot.Tests;

// This creates input bytes only. All parsing, validation, installation and reuse
// assertions call the linked production implementation.
internal sealed class BundleFixture : IDisposable
{
    internal const string RootName = "upilot-mcp-server";
    internal const string Version = "1.2.3";
    internal const string Commit = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    // /private/tmp is canonical on macOS (/tmp and /var can be symlink aliases).
    // Using it makes ownership assertions compare the actual path returned by realpath.
    internal string DirectoryPath { get; } = Path.Combine(
        System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.OSX) ? "/private/tmp" : Path.GetTempPath(),
        "UPilot Mac tests 空格 " + Guid.NewGuid().ToString("N"));
    internal string ArchivePath => Path.Combine(DirectoryPath, "candidate.zip");
    internal string HomePath => Path.Combine(DirectoryPath, "private HOME");
    internal string CachePath => Path.Combine(HomePath, "Library", "Caches", "UPilot", "RuntimeCache");
    internal JObject Metadata { get; }
    internal List<Member> Members { get; } = new();
    internal JArray Inventory => (JArray)Metadata["inventory"];
    internal bool PreserveForDiagnosis { get; set; }

    internal BundleFixture(bool links = false)
    {
        Directory.CreateDirectory(DirectoryPath);
        Metadata = new JObject
        {
            ["schemaVersion"] = 1, ["format"] = "zip-directory-v1", ["platform"] = "macos",
            ["rootDirectory"] = RootName, ["architecture"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64 ? "x64" : "arm64", ["minOsVersion"] = "15.0",
            ["serverVersion"] = Version, ["upmVersion"] = Version, ["channel"] = "release",
            ["commitSha"] = Commit, ["protocolVersion"] = "1", ["workerPath"] = RootName,
            ["versionOutput"] = $"upilot-mcp {Version} channel=release commit={Commit} protocol=1",
            ["candidate"] = true, ["signing"] = "ad-hoc", ["notarized"] = false,
            ["inventory"] = new JArray()
        };
        Add(RootName, "file", 493, Encoding.UTF8.GetBytes("#!/bin/sh\nprintf 'fixture worker\\n'\n"));
        Add("_internal", "directory", 493, Array.Empty<byte>());
        Add("_internal/data.txt", "file", 420, Encoding.UTF8.GetBytes("immutable fixture payload"));
        if (links)
        {
            Add("_internal/link", "symlink", 511, Encoding.UTF8.GetBytes("data.txt"));
            Add("alias", "symlink", 511, Encoding.UTF8.GetBytes("_internal"));
        }
    }

    internal void Add(string path, string type, int mode, byte[] bytes)
    {
        var item = new JObject { ["path"] = path, ["type"] = type, ["mode"] = mode, ["sizeBytes"] = bytes.Length };
        if (type == "file") item["sha256"] = Hash(bytes);
        if (type == "symlink") item["target"] = Encoding.UTF8.GetString(bytes);
        Inventory.Add(item);
        Members.Add(new Member(RootName + "/" + path + (type == "directory" ? "/" : ""), type, mode, bytes));
    }

    internal void Write(Action<List<Member>> mutateArchive = null, string rawMetadata = null)
    {
        var entries = new List<Member>
        {
            new(RootName + "/", "directory", 493, Array.Empty<byte>()),
            new(RootName + "/bundle.json", "file", 420, Encoding.UTF8.GetBytes(rawMetadata ?? Metadata.ToString(Formatting.None)))
        };
        entries.AddRange(Members);
        mutateArchive?.Invoke(entries);
        using (var file = File.Create(ArchivePath))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            foreach (var member in entries)
            {
                var entry = zip.CreateEntry(member.Name, CompressionLevel.Optimal);
                int type = member.Type == "directory" ? 0x4000 : member.Type == "symlink" ? 0xa000 : member.Type == "file" ? 0x8000 : 0x1000;
                entry.ExternalAttributes = unchecked(((type | member.Mode) << 16) | (member.Type == "directory" ? 16 : 0));
                using var stream = entry.Open();
                stream.Write(member.Bytes, 0, member.Bytes.Length);
            }
        }
        // ZipArchive selects its host OS for version-made-by. Fixture inputs are
        // deliberately Unix archives even when the portable parser runs on Windows.
        var bytes = File.ReadAllBytes(ArchivePath);
        for (var i = 0; i + 46 <= bytes.Length; i++)
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4b && bytes[i + 2] == 1 && bytes[i + 3] == 2)
                bytes[i + 5] = 3;
        File.WriteAllBytes(ArchivePath, bytes);
    }

    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    internal static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        using var hash = SHA256.Create();
        return Convert.ToHexString(hash.ComputeHash(stream)).ToLowerInvariant();
    }

    public void Dispose()
    {
        // Only the exact unique directory constructed by this fixture is owned.
        if (!PreserveForDiagnosis && Directory.Exists(DirectoryPath)) Directory.Delete(DirectoryPath, true);
    }

    internal sealed record Member(string Name, string Type, int Mode, byte[] Bytes);
}
