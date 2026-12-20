using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public abstract class FlowYamlFixtureStep : FlowPhasedStepBase, IFlowStepMetadataProvider
    {
        private string _workspaceId;
        protected string DirectoryPath;
        protected abstract bool Prefab { get; }
        public FlowStepMetadata DescribeMetadata() => new() {
            allowedModes = new[] { "edit" }, requirements = new[] { "authoritativeEditor", "writeAccess" }, supportsBoundInputs = true,
            argumentSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            inputSchema = "{\"type\":\"object\",\"required\":[\"workspaceId\"],\"properties\":{\"workspaceId\":{\"type\":\"string\"}},\"additionalProperties\":false}",
            outputSchema = Prefab
                ? "{\"type\":\"object\",\"properties\":{\"verified\":{\"type\":\"boolean\"}},\"additionalProperties\":false}"
                : "{\"type\":\"object\",\"properties\":{\"verified\":{\"type\":\"boolean\"},\"segmentSize\":{\"type\":\"integer\"},\"concurrency\":{\"type\":\"integer\"},\"tokenNormalized\":{\"type\":\"boolean\"},\"unknownPreserved\":{\"type\":\"boolean\"},\"portsPreserved\":{\"type\":\"boolean\"},\"tokenCleared\":{\"type\":\"boolean\"},\"unsubmittedPreserved\":{\"type\":\"boolean\"}},\"additionalProperties\":false}",
        };
        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!AcceptedExecution) throw new InvalidOperationException("TEST_FLOW_OWNER_REQUIRED");
            _workspaceId = FlowCapabilityJson.String(FlowStepJsonCodec.ParseObject(ReadInputsJson(contextJson)), "workspaceId", required: true);
            var observed = ObserveResource(runId, instanceId, _workspaceId);
            var facts = FlowStepJsonCodec.ParseObject(observed.FactsJson);
            if (!observed.Verified || FlowCapabilityJson.Boolean(facts, "released")) throw new InvalidOperationException("TEST_WORKSPACE_REQUIRED");
            DirectoryPath = FlowCapabilityJson.String(facts, "path", required: true);
            if (Prefab) ProposePhase(runId, instanceId, "seed", "test.prefabSeed");
            else BeginSettings();
        }
        private sealed class SettingsObservation
        {
            internal long SegmentSize;
            internal int Concurrency;
            internal bool TokenNormalized, UnknownPreserved, PortsPreserved, TokenCleared, UnsubmittedPreserved;
        }
        private Task<SettingsObservation> _settings;
        private void BeginSettings()
        {
            string path = Path.Combine(DirectoryPath, "settings.json");
            _settings = Task.Run(() => {
                // Only this Case-owned document is changed; never switch the shared preferences path.
                const string original = "{\"githubApiToken\":\"old\",\"unknown\":{\"keep\":true},\"projectPorts\":{}}";
                File.WriteAllText(path, original);
                var candidate = new UPilotUserSettingsData { maxSegmentSizeBytes = 1048576, maxConcurrentSegmentRequests = 4 };
                if (!UPilotUserSettings.TrySaveGeneralSettings(path, candidate, "  flow-fixture-token  ", UPilotGeneralSettingsFields.All, out string error))
                    throw new InvalidOperationException(error);
                var actual = UPilotUserSettings.Load(path, out error);
                if (error.Length != 0) throw new InvalidOperationException(error);
                if (!UPilotUserSettings.TryReadGithubApiToken(path, out string token, out error))
                    throw new InvalidOperationException(error);
                var before = ReadSettingsDocument(original);
                var saved = ReadSettingsDocument(File.ReadAllText(path));
                var observation = new SettingsObservation {
                    SegmentSize = actual.maxSegmentSizeBytes,
                    Concurrency = actual.maxConcurrentSegmentRequests,
                    // Publish facts only, never credentials or the raw settings document.
                    TokenNormalized = token == "flow-fixture-token",
                    UnknownPreserved = XNode.DeepEquals(Field(saved, "unknown"), Field(before, "unknown")),
                    PortsPreserved = XNode.DeepEquals(Field(saved, "projectPorts"), Field(before, "projectPorts")),
                };
                if (!UPilotUserSettings.TrySaveGeneralSettings(path, candidate, "", UPilotGeneralSettingsFields.GithubToken, out error))
                    throw new InvalidOperationException(error);
                var cleared = ReadSettingsDocument(File.ReadAllText(path));
                var tokenField = Field(cleared, "githubApiToken");
                observation.TokenCleared = (string)tokenField.Attribute("type") == "string" && tokenField.Value.Length == 0;
                observation.UnsubmittedPreserved = new[] { "maxSegmentSizeBytes", "maxConcurrentSegmentRequests", "unknown", "projectPorts" }
                    .All(name => XNode.DeepEquals(Field(saved, name), Field(cleared, name)));
                return observation;
            });
        }
        private static XElement ReadSettingsDocument(string json)
        {
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            return XElement.Load(reader);
        }
        private static XElement Field(XElement document, string name) => document.Elements()
            .Single(field => ((string)field.Attribute("item") ?? field.Name.LocalName) == name);
        public override void ExecuteCommittedPhase(FlowCommittedPhase phase)
        {
            RequirePhase(phase, "test.prefabSeed");
            string absolute = Path.Combine(DirectoryPath, "fixture.prefab");
            string root = Path.GetFullPath(Application.dataPath) + Path.DirectorySeparatorChar;
            if (!absolute.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("TEST_ASSETS_WORKSPACE_REQUIRED");
            string assetPath = "Assets/" + absolute.Substring(root.Length).Replace('\\', '/');
            var target = new GameObject("FlowPrefabFixture");
            bool verified;
            try
            {
                target.AddComponent<Camera>();
                var prefab = PrefabUtility.SaveAsPrefabAsset(target, assetPath);
                verified = prefab != null && AssetDatabase.LoadAssetAtPath<GameObject>(assetPath)?.GetComponent<Camera>() != null;
            }
            finally { UnityEngine.Object.DestroyImmediate(target); }
            PublishOutput(phase.RunId, phase.InstanceId, "verified", verified ? "true" : "false");
            if (!verified) Fail("TEST_PREFAB_SEED_FAILED", "Native Camera prefab did not persist."); else Succeed();
        }
        public override string Poll(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!Prefab && IsRunning && _settings?.IsCompleted == true)
            {
                // This completed-task gate never synchronously waits for the worker on the Editor thread.
                _settings.GetAwaiter().GetResult();
                Succeed();
            }
            return base.Poll(runId, instanceId, contextJson, arguments);
        }
        public override string Cleanup(string runId, string instanceId, string contextJson, string arguments)
        {
            if (!Prefab && _settings != null)
            {
                if (!_settings.IsCompleted) return ResultJson("Running");
                if (_settings.Status == TaskStatus.RanToCompletion)
                {
                    var result = _settings.Result;
                    PublishOutput(runId, instanceId, "verified", "true");
                    PublishOutput(runId, instanceId, "segmentSize", result.SegmentSize.ToString(CultureInfo.InvariantCulture));
                    PublishOutput(runId, instanceId, "concurrency", result.Concurrency.ToString(CultureInfo.InvariantCulture));
                    foreach (var fact in new[] { ("tokenNormalized", result.TokenNormalized), ("unknownPreserved", result.UnknownPreserved),
                        ("portsPreserved", result.PortsPreserved), ("tokenCleared", result.TokenCleared), ("unsubmittedPreserved", result.UnsubmittedPreserved) })
                        PublishOutput(runId, instanceId, fact.Item1, fact.Item2 ? "true" : "false");
                }
            }
            return ResultJson("Succeeded");
        }
    }
    [FlowStep("test.prefab_seed", Subtitle = "准备测试预制体", Description = "仅供测试包使用，在精确的当前 Case 工作区内准备带原生 Camera 的预制体夹具。")]
    public sealed class FlowPrefabFixtureStep : FlowYamlFixtureStep { protected override bool Prefab => true; }
    [FlowStep("test.settings_roundtrip", Subtitle = "验证测试设置往返读写", Description = "仅供测试包使用，针对隔离工作区文档验证设置事务。")]
    public sealed class FlowSettingsFixtureStep : FlowYamlFixtureStep { protected override bool Prefab => false; }
}
