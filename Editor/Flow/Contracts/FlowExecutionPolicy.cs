using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    public interface IFlowVerboseLogHost { void WriteFlowVerbose(string message); }
    /// <summary>Immutable accepted authoring options. Core owns all execution decisions.</summary>
    public sealed class FlowExecutionSettings
    {
        private readonly IReadOnlyDictionary<string, bool> _booleans;
        private readonly IReadOnlyDictionary<string, int> _integers;
        private readonly IReadOnlyDictionary<string, string> _strings;
        public bool Headed => _booleans["Headed"];
        public bool DebugOnFailure => _booleans["DebugOnFailure"];
        public bool StopOnFirstFailure => _booleans["StopOnFirstFailure"];
        public bool ContinueOnStepFailure => _booleans["ContinueOnStepFailure"];
        public bool ScreenshotOnFailure => _booleans["ScreenshotOnFailure"];
        public bool RequireOfficialHost => _booleans["RequireOfficialHost"];
        public bool RequireOfficialPointerDriver => _booleans["RequireOfficialPointerDriver"];
        public bool RequireInputSystemKeyboardDriver => _booleans["RequireInputSystemKeyboardDriver"];
        public bool Unattended => _booleans["Unattended"];
        public bool EnableVerboseLog => _booleans["EnableVerboseLog"];
        public string LogLevel => _strings.TryGetValue("LogLevel", out var level) ? level : EnableVerboseLog ? "Debug" : null;
        public bool GenerateSingleReport => _booleans["GenerateSingleReport"];
        public int DefaultTimeoutMs => _integers["DefaultTimeoutMs"];
        public int PreStepDelayMs => _integers["PreStepDelayMs"];
        public int PauseTimeoutMs => _integers["PauseTimeoutMs"];
        public int CaseIndex => _integers["CaseIndex"];
        public int TotalCases => _integers["TotalCases"];
        public string ReportOutputPath => _strings["ReportOutputPath"];
        public string ScreenshotPath => _strings["ScreenshotPath"];

        public string ExecutionSource => _strings["ExecutionSource"];
        public string PauseTimeoutPolicy => _strings["PauseTimeoutPolicy"];
        public FlowExecutionSettings(IDictionary<string, bool> booleans, IDictionary<string, int> integers,
            IDictionary<string, string> strings)
        {
            _booleans = new ReadOnlyDictionary<string, bool>(new Dictionary<string, bool>(booleans, StringComparer.Ordinal));
            _integers = new ReadOnlyDictionary<string, int>(new Dictionary<string, int>(integers, StringComparer.Ordinal));
            _strings = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(strings, StringComparer.Ordinal));
        }
    }

    public sealed class FlowExecutionSourceGroup
    {
        public string SourceId { get; }
        public IReadOnlyList<string> SelectionIds { get; }
        public FlowExecutionSourceGroup(string sourceId, IEnumerable<string> selectionIds)
        { SourceId = sourceId ?? throw new ArgumentNullException(nameof(sourceId));
          SelectionIds = Array.AsReadOnly((selectionIds ?? throw new ArgumentNullException(nameof(selectionIds))).ToArray()); }
    }

    public sealed class FlowExecutionPolicy
    {
        public const string Contract = "upilot.flow.execution-policy/3";
        public string ConfigurationPolicy { get; }
        public string ConfigurationIdentity { get; }
        public FlowExecutionSettings RunOptions { get; }
        public IReadOnlyList<FlowExecutionSourceGroup> SourceGroups { get; }
        public string CanonicalJson { get; }
        public FlowExecutionPolicy(string configurationPolicy, string configurationIdentity, FlowExecutionSettings runOptions,
            IEnumerable<FlowExecutionSourceGroup> sourceGroups, string canonicalJson)
        {
            ConfigurationPolicy = configurationPolicy; ConfigurationIdentity = configurationIdentity;
            RunOptions = runOptions ?? throw new ArgumentNullException(nameof(runOptions));
            SourceGroups = Array.AsReadOnly((sourceGroups ?? throw new ArgumentNullException(nameof(sourceGroups))).ToArray());
            CanonicalJson = canonicalJson ?? throw new ArgumentNullException(nameof(canonicalJson));
        }
    }
}
