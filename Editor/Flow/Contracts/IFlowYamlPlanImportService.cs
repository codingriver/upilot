using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Read-only authoring adapter. Preparation must not call factories, validation hosts or Unity.</summary>
    public interface IFlowYamlPlanImportService
    {
        IFlowYamlPreparedPlanImport Prepare(FlowYamlPlanImportRequest request, IFlowStepRegistry registry);
    }

    /// <summary>Detached preparation; compile only on the validation host's owning thread.</summary>
    public interface IFlowYamlPreparedPlanImport
    {
        bool CanCompile { get; }
        FlowPlanRequest Request { get; }
        // The existing compiler receives this preparation's exact request and original registry.
        FlowYamlPlanImportResult Compile(IFlowPlanCompilerService compiler, IFlowPlanValidationHost host);
    }

    public sealed class FlowYamlPlanExternalData
    {
        private readonly byte[] _bytes;
        public string ResolvedPath { get; }
        public string ExpectedSha256 { get; }
        public int ByteLength => _bytes.Length;
        public byte[] GetBytes() => (byte[])_bytes.Clone();
        public FlowYamlPlanExternalData(string path, byte[] bytes, string expectedSha256)
        { ResolvedPath = path; _bytes = (byte[])(bytes ?? throw new ArgumentNullException(nameof(bytes))).Clone(); ExpectedSha256 = expectedSha256; }
    }

    /// <summary>Explicit author declaration; never a host acquisition, invocation or lease.</summary>
    public sealed class FlowYamlPlanFixtureBinding
    {
        public string GroupId { get; }
        public FlowFixtureHost Host { get; }
        public string UiSessionProviderId { get; }
        public string SharedStateSchemaJson { get; }
        public string SharedStateDefaultsJson { get; }
        public long AcquireMs { get; }
        public long ReleaseMs { get; }
        public FlowFixtureLifecyclePolicy LifecyclePolicy { get; }
        public FlowYamlPlanFixtureBinding(string groupId, FlowFixtureHost host, string providerId,
            string schemaJson, string defaultsJson, long acquireMs, long releaseMs, FlowFixtureLifecyclePolicy lifecyclePolicy)
        {
            GroupId = groupId; Host = host; UiSessionProviderId = providerId;
            SharedStateSchemaJson = schemaJson; SharedStateDefaultsJson = defaultsJson;
            AcquireMs = acquireMs; ReleaseMs = releaseMs; LifecyclePolicy = lifecyclePolicy;
        }
    }

    public sealed class FlowYamlPlanImportRequest
    {
        private readonly byte[] _sourceBytes;
        public string SourcePath { get; }
        public string ExpectedSourceSha256 { get; }
        public string SourceFormat => "native-yaml";
        public string ProjectRoot { get; }
        // Only source preparation can supply a main-thread snapshot of registered package roots.
        internal Func<string, string> ResolvePackageGroup { get; }
        public byte[] GetSourceBytes() => (byte[])_sourceBytes.Clone();
        public FlowYamlPlanImportRequest(byte[] bytes, string sourcePath, string expectedSourceSha256, string projectRoot = null)
            : this(bytes, sourcePath, expectedSourceSha256, projectRoot, null) { }
        internal FlowYamlPlanImportRequest(byte[] bytes, string sourcePath, string expectedSourceSha256, string projectRoot,
            Func<string, string> resolvePackageGroup)
        {
            ResolvePackageGroup = resolvePackageGroup;
            _sourceBytes = (byte[])(bytes ?? throw new ArgumentNullException(nameof(bytes))).Clone();
            SourcePath = sourcePath ?? ""; ExpectedSourceSha256 = expectedSourceSha256; ProjectRoot = projectRoot;
        }
    }

    public sealed class FlowYamlPlanImportDiagnostic
    {
        public string Code { get; }
        public string Path { get; }
        public string Message { get; }
        public string Severity { get; }
        public int Line { get; }
        public int Column { get; }
        // In-process diagnostics only; never serialize the exception as a wire field.
        public Exception Exception { get; }
        public FlowYamlPlanImportDiagnostic(string code, string path, string message, string severity,
            int line = 0, int column = 0, Exception exception = null)
        { Code = code; Path = path; Message = message; Severity = severity; Line = line; Column = column; Exception = exception; }
    }

    public sealed class FlowYamlPlanImportResult
    {
        public bool Ok => Compilation?.Ok == true && Diagnostics.All(item => item.Severity != "error");
        public string SourceSha256 { get; }
        public string NormalizedSourceJson { get; }
        public string FrozenDataJson { get; }
        public string FrozenDataSha256 { get; }
        public FlowYamlPlanExternalData ExternalData { get; }
        public FlowPlanRequest Request { get; }
        public FlowCompileResult Compilation { get; }
        public IReadOnlyList<FlowYamlPlanImportDiagnostic> Diagnostics { get; }
        public FlowYamlPlanImportResult(string sourceHash, string normalized, string dataJson, string dataHash,
            FlowYamlPlanExternalData externalData, FlowPlanRequest request, FlowCompileResult compilation,
            IEnumerable<FlowYamlPlanImportDiagnostic> diagnostics)
        {
            SourceSha256 = sourceHash; NormalizedSourceJson = normalized; FrozenDataJson = dataJson;
            FrozenDataSha256 = dataHash; ExternalData = externalData; Request = request; Compilation = compilation;
            Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
        }
    }
}
