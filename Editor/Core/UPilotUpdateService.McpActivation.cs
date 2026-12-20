// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal sealed class McpRuntimeActivationDependencies
    {
        internal Func<Task> ProbeAsync;
        internal Func<Task<string>> ReadAsync;
        internal Func<string, string, Task> WriteAsync;
        internal Action ValidateContext;
        internal CancellationToken CancellationToken;
        internal Action<string> RequireAuthorization, ApplyVerifiedDocument;
    }

    public sealed partial class UPilotUpdateService
    {
        internal static async Task ActivateMcpPreparedRuntimeAsync(string operationId, string path, string version,
            bool allowTargetPackage)
        {
            await UPilotMcpServerManager.Instance.ApplyUpdateRuntimeAsync(operationId, () =>
                ActivateMcpPreparedRuntimeCoreAsync(operationId, path, version, allowTargetPackage));
        }

        private static async Task ActivateMcpPreparedRuntimeCoreAsync(string operationId, string path, string version,
            bool allowTargetPackage)
        {
            var record = UPilotMcpUpdateService.CurrentForOperation(operationId) ??
                throw new InvalidOperationException("The original MCP update is unavailable.");
            var budget = record.Budget(600000);
            var configPath = UPilotProjectConfig.ConfigPath;
            using var cancellation = new CancellationTokenSource();
            void ObserveCancellation()
            {
                if (!IsCurrentRunningOperation(operationId)) cancellation.Cancel();
            }
            OperationStatusChanged += ObserveCancellation;
            try
            {
                void ValidateContext()
                {
                    RequireAutomaticSideEffect(operationId, requireLoadedTarget: allowTargetPackage);
                    budget.ThrowIfExpired("The original MCP update deadline expired during activation.");
                    cancellation.Token.ThrowIfCancellationRequested();
                    UPilotMcpUpdateService.RequireProcessIdentity(record,
                        System.Diagnostics.Process.GetCurrentProcess().Id, UPilotBridge.GetCurrentProcessCreatedAt());
                    ValidateMcpPreparationContext(record, allowTargetPackage);
                }
                if (!string.IsNullOrWhiteSpace(record.targetPythonLockSha256))
                {
                    ValidateContext();
                    await Task.Run(() => ValidatePreparedPythonPath(path), cancellation.Token);
                    ValidateContext();
                    UPilotServerRuntimeService.SaveRuntimeSelection(UPilotServerRuntimeMode.Python, path, config =>
                    {
                        config.runtime.pythonLockSha256 = record.targetPythonLockSha256;
                        config.runtime.serverExePath = "";
                        config.runtime.serverVersion = "";
                        UPilotProjectConfig.Save(config, updateEndpoints: false, expectedRuntime: record.expectedRuntimeJson,
                            bindPython: true, requireWriteApproval: true);
                    });
                }
                else await ActivateMcpRuntimeTransactionAsync(record.expectedRuntimeJson, path, version,
                    new McpRuntimeActivationDependencies
                    {
                        ProbeAsync = () => Task.Run(() => ValidatePreparedPythonPath(path), cancellation.Token),
                        ReadAsync = () => Task.Run(() => File.ReadAllText(configPath, Encoding.UTF8)),
                        WriteAsync = (original, candidate) => Task.Run(() =>
                        {
                            record.Budget(600000).ThrowIfExpired("The original MCP update deadline expired before activation.");
                            cancellation.Token.ThrowIfCancellationRequested();
                            // Preserve any concurrent configuration edits, including write permission.
                            if (File.ReadAllText(configPath, Encoding.UTF8) != original)
                                throw new InvalidDataException("The project configuration changed before activation; it was not overwritten.");
                            UPilotPortRegistry.AtomicWrite(configPath, candidate);
                        }),
                        CancellationToken = cancellation.Token,
                        ValidateContext = ValidateContext,
                        RequireAuthorization = json =>
                        {
                            if (UPilotProjectConfig.Parse(json).safety?.writeAccessApproved != true)
                                throw new InvalidDataException("Project write authorization was revoked.");
                        },
                        ApplyVerifiedDocument = UPilotProjectConfig.ApplyVerifiedDocument,
                    }, UPilotPythonRuntimeSettings.ReadBinding());
                await UPilotMcpUpdateService.UpdateExpectedRuntimeAsync(operationId);
            }
            finally { OperationStatusChanged -= ObserveCancellation; }
        }

        internal static async Task ActivateMcpRuntimeTransactionAsync(string expectedRuntimeJson, string path,
            string version, McpRuntimeActivationDependencies dependencies, UPilotLocalPythonBinding binding = null)
        {
            void Validate()
            {
                dependencies.CancellationToken.ThrowIfCancellationRequested();
                dependencies.ValidateContext();
            }
            Validate();
            await dependencies.ProbeAsync();
            Validate();
            var original = await dependencies.ReadAsync();
            Validate();
            dependencies.RequireAuthorization(original);
            var document = ParseMcpActivationDocument(original, expectedRuntimeJson, binding);
            var runtime = document.Element("runtime");
            runtime.Element("mode").Value = "exe";
            runtime.Element("serverExePath").Value = path;
            runtime.Element("serverVersion").Value = version;
            var candidate = UPilotUserSettings.SerializeDocument(document);
            var targetRuntime = JsonUtility.ToJson(UPilotProjectConfig.Parse(candidate).runtime);
            Validate();
            await dependencies.WriteAsync(original, candidate);
            Validate();
            var actual = await dependencies.ReadAsync();
            Validate();
            dependencies.RequireAuthorization(actual);
            ParseMcpActivationDocument(actual, targetRuntime);
            // Only verified bytes may become the runtime/baseline used by the next UPM action.
            dependencies.ApplyVerifiedDocument(actual);
        }

        private static void ValidatePreparedPythonPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
                throw new FileNotFoundException("已准备的 Python 解释器已不可用。", path);
        }

        private static XElement ParseMcpActivationDocument(string json, string expectedRuntimeJson, UPilotLocalPythonBinding binding = null)
        {
            if (string.IsNullOrWhiteSpace(json)) throw new InvalidDataException("The actual project configuration is missing.");
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            var root = XElement.Load(reader);
            while (reader.Read())
                if (reader.NodeType != XmlNodeType.Whitespace && reader.NodeType != XmlNodeType.SignificantWhitespace)
                    throw new InvalidDataException("The project configuration must contain one JSON object.");
            if ((string)root.Attribute("type") != "object" ||
                root.DescendantsAndSelf().Where(x => (string)x.Attribute("type") == "object").Any(x => x.Elements().GroupBy(e => e.Name).Any(g => g.Count() > 1)))
                throw new InvalidDataException("The project configuration contains an invalid object or duplicate properties.");
            var runtime = RequireMcpProperty(root, "runtime", "object");
            foreach (var name in new[] { "mode", "serverExePath", "serverVersion" })
                RequireMcpProperty(runtime, name, "string");
            var safety = RequireMcpProperty(root, "safety", "object");
            if (RequireMcpProperty(safety, "writeAccessApproved", "boolean").Value != "true")
                throw new InvalidDataException("Project write authorization was revoked.");
            var observed = UPilotPythonRuntimeSettings.ApplyBinding(UPilotProjectConfig.Parse(json).runtime, binding);
            if (JsonUtility.ToJson(observed) != expectedRuntimeJson)
                throw new InvalidDataException("The actual Server runtime differs from the frozen runtime.");
            foreach (var element in root.DescendantsAndSelf())
                if ((string)element.Attribute("type") == "null") element.RemoveNodes();
            return root;
        }

        private static XElement RequireMcpProperty(XElement root, string name, string type)
        {
            var property = root.Element(name);
            if (property == null || (string)property.Attribute("type") != type)
                throw new InvalidDataException("The project configuration field " + name + " is missing or has the wrong type.");
            return property;
        }
    }
}
