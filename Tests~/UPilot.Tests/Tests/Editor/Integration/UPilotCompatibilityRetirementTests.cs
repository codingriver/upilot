using System;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotCompatibilityRetirementTests
    {
        [Test]
        public async Task ServerBundleAcceptsCurrentMetadataAndRejectsUnmarkedExecutables()
        {
            await Task.Run(() =>
            {
                var root = Path.Combine(Path.GetTempPath(), "upilot-bundle-contract-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                try
                {
                    var path = Path.Combine(root, "server.exe");
                    File.WriteAllBytes(path, new byte[2]);
                    Assert.Throws<InvalidDataException>(() => UPilotServerBundle.ReadMetadata(path));
                    File.WriteAllBytes(path, new byte[32]);
                    Assert.Throws<InvalidDataException>(() => UPilotServerBundle.ReadMetadata(path));
                    var digest = new string('a', 64);
                    var json = "{\"formatVersion\":1,\"architecture\":\"x64\",\"payloadSha256\":\"" + digest +
                        "\",\"runtimeSha256\":\"" + digest + "\",\"runtimeFileName\":\"upilot-mcp-server.exe\",\"versionOutput\":\"0.3.67\"}";
                    WriteBundle(path, json);
                    Assert.That(UPilotServerBundle.ReadMetadata(path).payloadSha256, Is.EqualTo(digest));
                    WriteBundle(path, json.Replace("\"formatVersion\":1", "\"formatVersion\":2"));
                    Assert.Throws<InvalidDataException>(() => UPilotServerBundle.ReadMetadata(path));
                }
                finally { Directory.Delete(root, true); }
            });
        }

        [Test]
        public async Task SkillMetadataRequiresExplicitCurrentSchemaWithoutRewritingHistory()
        {
            await Task.Run(() =>
            {
                var root = Path.Combine(Path.GetTempPath(), "upilot-skill-contract-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(root);
                try
                {
                    var path = Path.Combine(root, ".upilot-install.json");
                    var loader = typeof(UPilotAgentSetup).GetMethod("TryLoadSkillInstallMetadata", BindingFlags.NonPublic | BindingFlags.Static);
                    Assert.That(loader, Is.Not.Null);
                    var digest = new string('a', 64);
                    var current = "{\"schemaVersion\":2,\"templateVersion\":1,\"contentSha256\":\"" + digest +
                        "\",\"templateSha256\":\"" + digest + "\",\"renderedAt\":\"2026-11-02T00:00:00Z\"," +
                        "\"renderContext\":{\"projectPath\":\"fixture\",\"mcpUrl\":\"http://127.0.0.1:8011/mcp\",\"healthUrl\":\"http://127.0.0.1:8011/health\",\"upilotPackageVersion\":\"0.3.67\"}}";
                    File.WriteAllText(path, current);
                    Assert.That((bool)loader.Invoke(null, new object[] { root, null }), Is.True);
                    foreach (var schema in new[] { "0", "1", "true", "\"2\"", null })
                    {
                        var invalid = current.Replace("\"schemaVersion\":2,", schema == null ? "" : "\"schemaVersion\":" + schema + ",");
                        File.WriteAllText(path, invalid);
                        Assert.That((bool)loader.Invoke(null, new object[] { root, null }), Is.False, schema ?? "missing schema");
                        Assert.That(File.ReadAllText(path), Is.EqualTo(invalid));
                    }
                }
                finally { Directory.Delete(root, true); }
            });
        }

        [Test]
        public void InputWireRejectsRetiredWindowSelectorsBeforeDispatch()
        {
            Assert.DoesNotThrow(() => UPilotWindowInputRegistry.ValidatePayload<MouseEventPayload>("{\"payload\":{\"windowInstanceId\":\"123\",\"action\":\"click\"}}"));
            Assert.Throws<ArgumentException>(() => UPilotWindowInputRegistry.ValidatePayload<MouseEventPayload>("{\"payload\":{\"targetWindow\":\"Game\"}}"));
            Assert.Throws<ArgumentException>(() => UPilotWindowInputRegistry.ValidatePayload<KeyboardEventPayload>("{\"payload\":{\"targetWindow\":\"Scene\"}}"));
            Assert.Throws<ArgumentException>(() => UPilotWindowInputRegistry.ValidatePayload<DragDropPayload>("{\"payload\":{\"sourceWindow\":\"Project\"}}"));
        }

        private static void WriteBundle(string path, string json)
        {
            var bytes = Encoding.UTF8.GetBytes(json);
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write(new byte[16]);
            writer.Write(bytes);
            writer.Write((uint)bytes.Length);
            writer.Write(Encoding.ASCII.GetBytes("UPBNDL01"));
        }
    }
}
