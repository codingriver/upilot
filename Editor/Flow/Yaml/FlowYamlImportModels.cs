using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;

namespace CodingRiver.UPilot.Flow.Yaml
{
    /// <summary>Exact authored UTF-8 bytes. The source hash includes an existing BOM.</summary>
    public sealed class FlowYamlImportSource
    {
        private readonly byte[] _bytes;
        public string SourcePath { get; }
        public byte[] GetBytes() => (byte[])_bytes.Clone();
        public FlowYamlImportSource(byte[] bytes, string sourcePath = "")
        { _bytes = (byte[])(bytes ?? throw new ArgumentNullException(nameof(bytes))).Clone(); SourcePath = sourcePath ?? ""; }
        public static FlowYamlImportSource FromText(string text, string sourcePath = "") =>
            new(new UTF8Encoding(false, true).GetBytes(text ?? throw new ArgumentNullException(nameof(text))), sourcePath);
        internal string Text()
        {
            int start = _bytes.Length >= 3 && _bytes[0] == 239 && _bytes[1] == 187 && _bytes[2] == 191 ? 3 : 0;
            return new UTF8Encoding(false, true).GetString(_bytes, start, _bytes.Length - start);
        }
    }

    public sealed class FlowYamlImportOptions
    {
        public long TotalBudgetMs { get; }
        public int DefaultTimeoutMs { get; }
        public int CleanupTimeoutMs { get; }
        public FlowTimeoutDefaults TimeoutDefaults { get; }
        public IReadOnlyDictionary<string, string> ActionStepIds { get; }
        public string ProbeStepId { get; }
        public int PreStepDelayMs { get; }
        public FlowYamlFixtureBinding FixtureBinding { get; }
        public bool AllowUndeclaredFixtureBinding { get; }
        public FlowYamlImportOptions(long totalBudgetMs, IReadOnlyDictionary<string, string> actionStepIds,
            string probeStepId = null, int defaultTimeoutMs = 60000, int cleanupTimeoutMs = 10000,
            int preStepDelayMs = 0,
            FlowYamlFixtureBinding fixtureBinding = null, bool allowUndeclaredFixtureBinding = false, int modeTimeoutMs = FlowTimeoutDefaults.DefaultModeMs, IReadOnlyDictionary<string, int> stepTimeoutOverrides = null)
        {
            TimeoutDefaults = new FlowTimeoutDefaults(step: defaultTimeoutMs, cleanup: cleanupTimeoutMs, mode: modeTimeoutMs, stepOverrides: stepTimeoutOverrides);
            TotalBudgetMs = totalBudgetMs; DefaultTimeoutMs = defaultTimeoutMs; CleanupTimeoutMs = cleanupTimeoutMs;
            FixtureBinding = fixtureBinding;
            AllowUndeclaredFixtureBinding = allowUndeclaredFixtureBinding;
            ActionStepIds = Freeze(actionStepIds); ProbeStepId = probeStepId; PreStepDelayMs = preStepDelayMs;
            if (preStepDelayMs < 0 || preStepDelayMs > 60000) throw new ArgumentOutOfRangeException(nameof(preStepDelayMs));
        }
        private static IReadOnlyDictionary<string, string> Freeze(IReadOnlyDictionary<string, string> values) =>
            new ReadOnlyDictionary<string, string>((values ?? new Dictionary<string, string>()).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));
    }

    public sealed class FlowYamlSourceLocation
    {
        public string SourcePath { get; }
        public int Line { get; }
        public int Column { get; }
        public FlowYamlSourceLocation(string sourcePath, int line, int column)
        { SourcePath = sourcePath; Line = line; Column = column; }
    }

    public sealed class FlowYamlImportDiagnostic
    {
        public string Code { get; }
        public string Path { get; }
        public string Message { get; }
        public int Line { get; }
        public int Column { get; }
        public Exception Exception { get; }
        public string Severity { get; }
        public FlowYamlImportDiagnostic(string code, string path, string message, int line = 0, int column = 0, Exception exception = null, string severity = "error")
        { Code = code; Path = path; Message = message; Line = line; Column = column; Exception = exception; Severity = severity; }
    }

    public sealed class FlowYamlImportResult
    {
        public bool Ok => Compilation?.Ok == true && Diagnostics.All(item => item.Severity != "error");
        public string SourceSha256 { get; }
        /// <summary>Lossless supported source fields, metadata and resolved row snapshots, also retained when lowering is unsupported.</summary>
        public string NormalizedSourceJson { get; }
        public string FrozenDataJson { get; }
        /// <summary>Hash of exact FrozenDataJson UTF-8, not a claim about original external-file bytes.</summary>
        public string FrozenDataSha256 { get; }
        /// <summary>Validated supplied bytes and path/hash identity; does not assert a disk read or current file contents.</summary>
        public FlowYamlFrozenExternalData ExternalData { get; }
        public FlowPlanRequest Request { get; }
        public FlowCompileResult Compilation { get; }
        public IReadOnlyList<FlowYamlImportDiagnostic> Diagnostics { get; }
        public FlowYamlImportResult(string sourceHash, string normalized, string data, string dataHash, FlowPlanRequest request,
            FlowCompileResult compilation, IEnumerable<FlowYamlImportDiagnostic> diagnostics)
            : this(sourceHash, normalized, data, dataHash, request, compilation, diagnostics, null) { }
        public FlowYamlImportResult(string sourceHash, string normalized, string data, string dataHash, FlowPlanRequest request,
            FlowCompileResult compilation, IEnumerable<FlowYamlImportDiagnostic> diagnostics, FlowYamlFrozenExternalData externalData)
        {
            SourceSha256 = sourceHash; NormalizedSourceJson = normalized; FrozenDataJson = data; FrozenDataSha256 = dataHash;
            Request = request; Compilation = compilation; Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
            ExternalData = externalData;
        }
    }
}
