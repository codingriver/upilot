using System;
using System.IO;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    public sealed class FlowRunnerSettingsTests
    {
        [TestCase("{}")]
        [TestCase("{\"features\":{\"flow\":{}}}")]
        [TestCase("{\"features\":{\"flow\":{\"runner\":{}}}}")]
        public void MissingFieldsDefaultToBothKinds(string json)
        {
            var value = FlowRunnerSettings.ReadDocument(json);
            Assert.That(value.scanJsonYaml && value.scanCSharp, Is.True);
            var project = UPilotProjectConfig.Parse(json);
            Assert.That(project.features.flow.runner.scanJsonYaml && project.features.flow.runner.scanCSharp, Is.True);
        }

        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public async Task SaveOnlyRunnerFlagsPreservesOtherProjectConfiguration(bool json, bool code)
        {
            string directory = Path.Combine(Path.GetTempPath(), "upilot-runner-settings-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, ".upilot", "config.json");
            try
            {
                await Task.Run(() => {
                    Directory.CreateDirectory(Path.GetDirectoryName(path));
                    File.WriteAllText(path, "{\"unknown\":{\"value\":5},\"features\":{\"other\":true,\"flow\":{\"providers\":{\"python\":{\"enabled\":true}},\"runner\":{\"future\":\"keep\"}}}}");
                });
                string actual = await Task.Run(() => FlowRunnerSettings.SaveDocument(path,
                    new UPilotFlowRunnerConfig { scanJsonYaml = json, scanCSharp = code }));
                var value = FlowRunnerSettings.ReadDocument(actual);
                Assert.That(value.scanJsonYaml, Is.EqualTo(json)); Assert.That(value.scanCSharp, Is.EqualTo(code));
                var root = FlowStepJsonCodec.ParseObject(actual);
                Assert.That(root.Element("unknown")?.Element("value")?.Value, Is.EqualTo("5"));
                Assert.That(root.Element("features")?.Element("other")?.Value, Is.EqualTo("true"));
                Assert.That(root.Element("features")?.Element("flow")?.Element("providers")?.Element("python")?.Element("enabled")?.Value, Is.EqualTo("true"));
                Assert.That(root.Element("features")?.Element("flow")?.Element("runner")?.Element("future")?.Value, Is.EqualTo("keep"));
                var parsed = UPilotProjectConfig.Parse(actual).features.flow.runner;
                Assert.That(parsed.scanJsonYaml, Is.EqualTo(json)); Assert.That(parsed.scanCSharp, Is.EqualTo(code));
            }
            finally { await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, true); }); }
        }

        [Test]
        public async Task MissingInitialConfigurationCreatesOnlyRequestedFields()
        {
            string directory = Path.Combine(Path.GetTempPath(), "upilot-runner-settings-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, ".upilot", "config.json");
            try
            {
                var actual = await Task.Run(() => FlowRunnerSettings.SaveDocument(path,
                    new UPilotFlowRunnerConfig { scanJsonYaml = false, scanCSharp = true }));
                Assert.That(FlowRunnerSettings.ReadDocument(actual).scanJsonYaml, Is.False);
                Assert.That(File.Exists(path), Is.True);
            }
            finally { await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, true); }); }
        }

        [TestCase("{")]
        [TestCase("{\"features\":5}")]
        public async Task CorruptExistingConfigurationIsNotOverwritten(string content)
        {
            string directory = Path.Combine(Path.GetTempPath(), "upilot-runner-settings-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, "config.json");
            try
            {
                await Task.Run(() => { Directory.CreateDirectory(directory); File.WriteAllText(path, content); });
                Exception observed = null;
                try { await Task.Run(() => FlowRunnerSettings.SaveDocument(path, new UPilotFlowRunnerConfig())); }
                catch (Exception error) { observed = error; }
                Assert.That(observed, Is.Not.Null);
                Assert.That(await Task.Run(() => File.ReadAllText(path)), Is.EqualTo(content));
            }
            finally { await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, true); }); }
        }
    }
}
