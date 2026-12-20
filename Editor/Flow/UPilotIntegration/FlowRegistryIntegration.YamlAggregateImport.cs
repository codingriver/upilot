using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Editor;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowYamlAggregatePlanImportService
    {
        public IFlowYamlAggregateSourcePreparation PrepareSources(FlowYamlAggregatePlanImportRequest request, CancellationToken cancellationToken = default) =>
            new AggregateSourcePreparation(request ?? throw new ArgumentNullException(nameof(request)), cancellationToken);

        public string CheckStartConfiguration(FlowPlan plan)
        {
            if (plan == null) return "FLOW_ACCEPTED_PLAN_REQUIRED";
            var policy = plan.ExecutionPolicy;
            if (policy == null) return "";
            var defaults = AggregateProjectDefaults();
            if (FlowSchemaApi.Property(FlowSchemaApi.Property(FlowJsonCodec.ParseObject(plan.CanonicalJson), "budget"), "runtimeTimeouts") == null)
            { defaults.Remove("RuntimeTimeouts"); defaults.Remove("StepTimeoutOverrides"); }
            if (plan.ReportTimeoutMs == 0)
                foreach (string key in new[] { "StepTimeoutMs", "CleanupTimeoutMs", "CaseTimeoutMs", "ModeTimeoutMs", "ReportTimeoutMs", "FailurePauseTimeoutMs", "FailurePauseManual" }) defaults.Remove(key);
            if (plan.Cases.All(item => item.FinallyTimeoutMs == 0)) defaults.Remove("FinallyTimeoutMs");
            if (policy.ConfigurationIdentity != AggHash(AggJson(defaults)))
            {
                // Previously accepted plans predate these optional authoring defaults.
                defaults.Remove("FixtureAcquireMs"); defaults.Remove("FixtureReleaseMs");
                if (policy.ConfigurationIdentity != AggHash(AggJson(defaults))) return "FLOW_YAML_PROJECT_DEFAULTS_CHANGED";
            }
            var options = policy.RunOptions;
            bool official = options.RequireOfficialHost || options.RequireOfficialPointerDriver;
            bool input = options.RequireInputSystemKeyboardDriver;
            if (!official && !input) return "";
            var groups = plan.Suite.FixtureGroups.SelectMany(group => group.SelectionIds.Select(selection => (selection, group)))
                .ToDictionary(pair => pair.selection, pair => pair.group, StringComparer.Ordinal);
            foreach (var selection in plan.Suite.Selection)
            {
                if (!groups.TryGetValue(selection.SelectionId, out var group)) return "FLOW_YAML_REQUIRED_FIXTURE_SCOPE_MISSING";
                string provider = group.LifecyclePolicy?.ProviderId ?? "";
                bool officialWithInput = FlowOfficialUiToolkit.IsOfficial(provider, group.UiSessionProviderId, input: true);
                bool hasOfficial = FlowOfficialUiToolkit.IsOfficial(provider, group.UiSessionProviderId) || officialWithInput;
                bool hasInput = provider == "unity.editor.ui-elements+input-system/1" && group.UiSessionProviderId == "unity.ui-elements+input-system/1"
                    || officialWithInput;
                if (official && !hasOfficial || input && !hasInput) return "FLOW_YAML_FIXTURE_REQUIREMENT_CONFLICT";
            }
            return "";
        }

        private static Dictionary<string, object> AggregateProjectDefaults(UPilotFlowProjectSettings settings = null)
        {
            settings ??= UPilotFlowProjectSettings.instance;
            return AggMap(("RuntimeTimeouts", settings.RuntimeTimeouts.Values().ToDictionary(item => item.Key, item => (object)item.Value)),
                ("StepTimeoutOverrides", settings.CaptureStepTimeoutOverrides().ToDictionary(item => item.Key, item => (object)item.Value)), ("FixtureAcquireMs", settings.FixtureAcquireMs), ("FixtureReleaseMs", settings.FixtureReleaseMs),
                ("StepTimeoutMs", settings.StepTimeoutMs), ("CleanupTimeoutMs", settings.CleanupTimeoutMs),
                ("CaseTimeoutMs", settings.AutomaticCaseTimeout ? 0 : settings.CaseTimeoutMs), ("ModeTimeoutMs", settings.ModeTimeoutMs),
                ("ReportTimeoutMs", settings.ReportTimeoutMs), ("FailurePauseTimeoutMs", settings.FailurePauseTimeoutMs), ("FailurePauseManual", settings.FailurePauseManual),
                ("FinallyTimeoutMs", settings.FinallyTimeoutMs), ("AlwaysEnableVerboseLog", settings.AlwaysEnableVerboseLog), ("LogLevel", settings.LogLevel.ToString()), ("PreStepDelayMs", settings.PreStepDelayMs),
                ("RequireOfficialHostByDefault", settings.RequireOfficialHostByDefault),
                ("RequireOfficialPointerDriverByDefault", settings.RequireOfficialPointerDriverByDefault),
                ("RequireInputSystemKeyboardDriverByDefault", settings.RequireInputSystemKeyboardDriverByDefault));
        }

        private sealed class AggregateSourceInfo
        {
            internal FlowYamlAggregateSource Source;
            internal string Hash;
            internal TestCaseDefinition Definition;
            internal FlowYamlPlanExternalData External;
            internal readonly List<FlowYamlPlanImportDiagnostic> Diagnostics = new();
        }

        private sealed class AggregateSourcePreparation : IFlowYamlAggregateSourcePreparation
        {
            private readonly FlowYamlAggregatePlanImportRequest _request;
            private readonly XElement _options;
            private readonly AggregateSourceInfo[] _sources;
            private readonly string _selection;
            private readonly CancellationToken _token;
            internal AggregateSourcePreparation(FlowYamlAggregatePlanImportRequest request, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                _token = token; _request = request; _options = FlowJsonCodec.ParseObject(request.OptionsJson);
                if (request.Sources.Count > 1000 || request.Sources.Any(source => source == null || source.ByteLength > 4 * 1024 * 1024))
                    throw new FormatException("FLOW_YAML_AGGREGATE_INPUT_LIMIT");
                long frozenBytes = request.Sources.Sum(source => (long)source.ByteLength + (source.ExternalData?.ByteLength ?? 0));
                if (frozenBytes > 4 * 1024 * 1024) throw new FormatException("FLOW_YAML_AGGREGATE_INPUT_LIMIT");
                string mode = AggField(_options, "sourceSelection")?.Value ?? "supplied";
                var selection = new XElement(AggField(_options, "selection"));
                var sources = request.Sources.ToArray();
                if (mode != "supplied") throw new FormatException("FLOW_YAML_SOURCE_SELECTION_UNSUPPORTED");
                if (sources.Select(source => source.SourcePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != sources.Length)
                    throw new FormatException("FLOW_YAML_SOURCE_DUPLICATE");
                if (AggLong(selection, "selectedCount") != sources.Length) throw new FormatException("FLOW_YAML_SELECTION_SOURCE_MISMATCH");
                _selection = AggJson(selection);
                var inspected = new List<AggregateSourceInfo>();
                bool exceeded = false;
                foreach (var source in sources)
                {
                    token.ThrowIfCancellationRequested();
                    var item = exceeded ? new AggregateSourceInfo { Source = source, Hash = AggHash(source.GetBytes()) } : Inspect(source, token);
                    if (!exceeded && source.ExternalData == null && item.External != null)
                        frozenBytes = checked(frozenBytes + item.External.ByteLength);
                    exceeded |= frozenBytes > 4 * 1024 * 1024;
                    if (exceeded)
                    {
                        item.External = null;
                        item.Diagnostics.Add(AggDiagnostic("FLOW_YAML_AGGREGATE_INPUT_LIMIT", source.SourcePath,
                            "The complete source and frozen external-data inventory exceeds 4 MiB; subsequent external files were not read.", true));
                    }
                    inspected.Add(item);
                }
                _sources = inspected.ToArray();
            }

            private static AggregateSourceInfo Inspect(FlowYamlAggregateSource source, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                byte[] bytes = source.GetBytes();
                var result = new AggregateSourceInfo { Source = source, Hash = AggHash(bytes), External = source.ExternalData };
                string path = source.SourcePath;
                if (result.Hash != source.ExpectedSha256)
                {
                    result.Diagnostics.Add(AggDiagnostic("FLOW_YAML_SOURCE_HASH_MISMATCH", path,
                        "The expected SHA256 does not match the exact supplied YAML bytes.", true));
                    return result;
                }
                try
                {
                    result.Definition = FlowYamlPlanImporter.InspectSource(new FlowYamlImportSource(bytes, path));
                    string csv = result.Definition.Data?.FromCsv, json = result.Definition.Data?.FromJson;
                    if ((!string.IsNullOrWhiteSpace(csv) || !string.IsNullOrWhiteSpace(json)) && result.External == null)
                    {
                        string relative = !string.IsNullOrWhiteSpace(csv) ? csv : json;
                        string resolved = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path)) ?? "", relative));
                        // Exactly one bounded file snapshot. No polling, writes, file retries or Unity calls.
                        using var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.Read);
                        if (stream.Length > 4 * 1024 * 1024) throw new FormatException("FLOW_YAML_EXTERNAL_DATA_LIMIT");
                        using var memory = new MemoryStream();
                        var buffer = new byte[8192]; int read;
                        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            if (memory.Length + read > 4 * 1024 * 1024) throw new FormatException("FLOW_YAML_EXTERNAL_DATA_LIMIT");
                            memory.Write(buffer, 0, read);
                        }
                        byte[] data = memory.ToArray();
                        result.External = new FlowYamlPlanExternalData(resolved, data, AggHash(data));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception error)
                {
                    result.Diagnostics.Add(AggDiagnostic(error is UPilotFlowException legacy ? legacy.ErrorCode : "FLOW_YAML_SOURCE_PREPARATION_FAILED",
                        path, "Source inspection or external-data freezing failed; original exception is retained.", true, error));
                }
                return result;
            }

            public string CaptureConfiguration()
            {
                var hosts = new List<object>();
                var handlesByType = new Dictionary<string, string[]>(StringComparer.Ordinal);
                for (int index = 0; index < _sources.Length; index++)
                {
                    _token.ThrowIfCancellationRequested();
                    var declaration = _sources[index].Definition?.Fixture.HostWindow;
                    if (declaration == null || _sources[index].Diagnostics.Any(item => item.Severity == "error"))
                    { hosts.Add(AggMap(("handles", Array.Empty<string>()))); continue; }
                    try
                    {
                        string[] handles = Array.Empty<string>();
                        if (declaration.ReopenIfOpen && !handlesByType.TryGetValue(declaration.Type, out handles))
                        {
                            handles = EditorWindowFixtureResources.FindWindowHandles(declaration.Type);
                            handlesByType.Add(declaration.Type, handles);
                        }
                        hosts.Add(AggMap(("handles", handles)));
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception error)
                    {
                        // Preserve the actual exception object until the caller's original visible sink.
                        _sources[index].Diagnostics.Add(AggDiagnostic("FLOW_YAML_HOST_FREEZE_FAILED", _sources[index].Source.SourcePath,
                            "The exact declared host baseline could not be frozen.", true, error));
                        hosts.Add(AggMap(("handles", Array.Empty<string>())));
                    }
                }
                return AggJson(AggMap(("projectDefaults", AggregateProjectDefaults()), ("hosts", hosts)));
            }

            public IFlowYamlPreparedAggregatePlanImport Prepare(string configurationJson, IFlowStepRegistry registry, CancellationToken cancellationToken = default) =>
                PrepareAggregate(_request, _options, _sources, _selection, FlowJsonCodec.ParseObject(configurationJson), registry, cancellationToken);
        }
    }
}
