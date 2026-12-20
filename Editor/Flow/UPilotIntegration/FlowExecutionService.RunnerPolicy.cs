using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Integration;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    // Immutable per-click authority; never retained in the presentation cache.
    internal sealed class FlowRunnerExecutionPolicy
    {
        internal string ProjectDefaultsJson { get; }
        internal string ConfigurationIdentity { get; }
        internal string RunOptionsJson { get; }
        internal bool ContinueOnCaseFailure { get; }

        internal FlowRunnerExecutionPolicy(string defaultsJson, string identity, string optionsJson, bool continueCases)
        {
            ProjectDefaultsJson = defaultsJson; ConfigurationIdentity = identity;
            RunOptionsJson = optionsJson; ContinueOnCaseFailure = continueCases;
        }

        // Only host handles are recaptured per YAML source. Project defaults belong to this click.
        internal string FreezeConfiguration(string configurationJson)
        {
            var configuration = FlowStepJsonCodec.ParseObject(configurationJson);
            FlowStepJsonCodec.SetProperty(configuration, "projectDefaults", FlowStepJsonCodec.ParseObject(ProjectDefaultsJson));
            return FlowStepJsonCodec.WriteJson(configuration);
        }

        internal string YamlOptionsJson()
        {
            var options = FlowStepJsonCodec.ParseObject("{\"configurationPolicy\":\"project-defaults\",\"selection\":{\"batchSize\":0,\"batchOffset\":0,\"totalAll\":1,\"selectedCount\":1,\"hasMore\":false,\"nextOffset\":1}}");
            FlowStepJsonCodec.SetProperty(options, "runOptions", FlowStepJsonCodec.ParseObject(RunOptionsJson));
            return FlowStepJsonCodec.WriteJson(options);
        }

        internal static XElement TimeoutDefaultsNode(XElement defaults)
        {
            var result = FlowStepJsonCodec.ParseObject("{}");
            foreach (var pair in new[] { ("stepMs", "StepTimeoutMs"), ("cleanupMs", "CleanupTimeoutMs"), ("caseMs", "CaseTimeoutMs"),
                ("finallyMs", "FinallyTimeoutMs"), ("modeMs", "ModeTimeoutMs"), ("reportMs", "ReportTimeoutMs"),
                ("fixtureAcquireMs", "FixtureAcquireMs"), ("fixtureReleaseMs", "FixtureReleaseMs"),
                ("runtime", "RuntimeTimeouts"), ("stepOverrides", "StepTimeoutOverrides") })
                if (FlowSchemaApi.Property(defaults, pair.Item2) is XElement value)
                    FlowStepJsonCodec.SetProperty(result, pair.Item1, new XElement(value));
            return result;
        }
        // Worker only, before source semantic validation. All structural checks remain in Core.
        internal string Apply(string json)
        {
            FlowStepJsonCodec.ValidateArtifactJson(json);
            var root = FlowStepJsonCodec.ParseObject(json);
            var defaults = FlowStepJsonCodec.ParseObject(ProjectDefaultsJson);
            FlowStepJsonCodec.SetProperty(root, "timeoutDefaults", TimeoutDefaultsNode(defaults));
            var groups = FlowSchemaApi.Property(FlowSchemaApi.Property(root, "executionPolicy"), "sourceGroups");
            var policy = FlowStepJsonCodec.ParseObject("{\"contract\":\"upilot.flow.execution-policy/3\",\"configurationPolicy\":\"project-defaults\"}");
            FlowStepJsonCodec.SetProperty(policy, "configurationIdentity", new XElement("root", new XAttribute("type", "string"), ConfigurationIdentity));
            FlowStepJsonCodec.SetProperty(policy, "runOptions", FlowStepJsonCodec.ParseObject(RunOptionsJson));
            if (groups == null)
            {
                var rows = FlowSuiteSource.Read(root, out _, required: true);
                FlowStepJsonCodec.RequireType(rows, "array");
                var group = FlowStepJsonCodec.ParseObject("{\"sourceId\":\"runner-source\"}");
                FlowStepJsonCodec.SetProperty(group, "selectionIds", new XElement("root", new XAttribute("type", "array"),
                    rows.Elements().Select(row => new XElement("item", new XAttribute("type", "string"),
                        FlowStepJsonCodec.RequiredString(row, "selectionId")))));
                group.Name = "item";
                groups = new XElement("root", new XAttribute("type", "array"), group);
            }
            FlowStepJsonCodec.SetProperty(policy, "sourceGroups", new XElement(groups));
            FlowStepJsonCodec.SetProperty(root, "executionPolicy", policy);
            if (!FlowSuiteSource.ReadSkipIntermediateFinally(root) || FlowSchemaApi.Property(root, "continueOnCaseFailure") == null)
                FlowStepJsonCodec.SetProperty(root, "continueOnCaseFailure", new XElement("root", new XAttribute("type", "boolean"),
                    ContinueOnCaseFailure ? "true" : "false"));
            return FlowStepJsonCodec.WriteJson(root);
        }
    }

    public sealed partial class FlowExecutionService
    {
        internal static FlowRunnerExecutionPolicy CaptureFlowRunnerPolicy(int sourceCount)
        {
            RequireMainThread();
            return FlowRegistryIntegration.CaptureRunnerPolicy(Path.GetFullPath(Path.Combine(Application.dataPath, "..")),
                UPilotFlowProjectSettings.instance, sourceCount);
        }

        internal static Task<FlowSourceValidationResult> ValidateFlowSourceForRunnerAsync(FlowSourceValidationRequest request,
            FlowRunnerExecutionPolicy policy, CancellationToken token)
        {
            RequireMainThread();
            if (policy == null) throw new ArgumentNullException(nameof(policy));
            if (SynchronizationContext.Current == null) throw new InvalidOperationException("FLOW_SOURCE_UNITY_SYNCHRONIZATION_CONTEXT_REQUIRED");
            Task OnMainThread(Action action, CancellationToken cancellation)
            { RequireMainThread(); cancellation.ThrowIfCancellationRequested(); action(); return Task.CompletedTask; }
            return ValidateFlowSourceWithBudgetAsync(request, OnMainThread, token, policy);
        }
    }
}
