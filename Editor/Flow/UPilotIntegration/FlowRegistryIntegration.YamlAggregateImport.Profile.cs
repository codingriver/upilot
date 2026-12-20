using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Yaml;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration
    {
        private const string AuthoringProfileRevision = "upilot.flow.authoring-profile/1";
        // Shared normalization authority for concise YAML and the Runner's frozen run policy.
        private static XElement AggregateRunOptions(string projectRoot, XElement options,
            XElement configuration, string selectionJson, List<FlowYamlPlanImportDiagnostic> diagnostics)
        {
            var selection = FlowJsonCodec.ParseObject(selectionJson);
            var defaults = AggField(configuration, "projectDefaults");
            var values = FlowJsonCodec.ParseObject(AggJson(AggMap(
                ("Headed", true), ("DefaultTimeoutMs", AggLong(defaults, "StepTimeoutMs", FlowTimeoutDefaults.DefaultStepMs)), ("DebugOnFailure", true),
                ("ReportOutputPath", ""), ("ScreenshotPath", ""), ("StopOnFirstFailure", false),
                ("ContinueOnStepFailure", false), ("ScreenshotOnFailure", true),
                ("RequireOfficialHost", false), ("RequireOfficialPointerDriver", false), ("RequireInputSystemKeyboardDriver", false),
                ("ExecutionSource", "direct"), ("Unattended", false),
                ("PauseTimeoutMs", AggLong(defaults, "FailurePauseTimeoutMs", 30000)), ("PauseTimeoutPolicy", AggBool(defaults, "FailurePauseManual") ? "manual" : "auto_abort"),
                ("EnableVerboseLog", false), ("LogLevel", AggField(defaults, "LogLevel")?.Value ?? "Info"),
                ("PreStepDelayMs", 0), ("GenerateSingleReport", false), ("CaseIndex", 0), ("TotalCases", 0))));
            var authored = AggField(options, "runOptions");
            foreach (var field in authored.Elements())
            {
                string name = FlowJsonSchema.Name(field);
                if (name != "LogLevel" && name != "EnableVerboseLog") AggPutNode(values, name, field);
            }
            if (AggField(options, "defaultTimeoutMs") != null)
            {
                if (AggField(authored, "DefaultTimeoutMs") != null
                    && AggLong(authored, "DefaultTimeoutMs") != AggLong(options, "defaultTimeoutMs"))
                    diagnostics.Add(AggDiagnostic("FLOW_YAML_TIMEOUT_OPTIONS_CONFLICT", "$options.defaultTimeoutMs",
                        "defaultTimeoutMs and runOptions.DefaultTimeoutMs must identify the same effective action budget.", true));
                AggPut(values, "DefaultTimeoutMs", AggLong(options, "defaultTimeoutMs"));
            }
            AggPut(values, "CaseIndex", AggLong(selection, "batchOffset"));
            AggPut(values, "TotalCases", AggLong(selection, "totalAll"));
            void Override(string name, object value)
            {
                string before = AggJson(AggField(values, name));
                if (before == AggJson(value)) return;
                AggPut(values, name, value);
                diagnostics.Add(AggDiagnostic("FLOW_YAML_PROJECT_OVERRIDE", "$options.runOptions." + name,
                    "The project default overrides this field; the exact effective value is frozen in the execution policy."));
            }
            AggPut(values, "EnableVerboseLog", AggText(AggField(values, "LogLevel")) == "Debug");
            if (AggBool(values, "Headed") && AggLong(defaults, "PreStepDelayMs") > 0)
                Override("PreStepDelayMs", AggLong(defaults, "PreStepDelayMs"));
            foreach (string name in new[] { "RequireOfficialHost", "RequireOfficialPointerDriver", "RequireInputSystemKeyboardDriver" })
                if (AggBool(defaults, name + "ByDefault")) Override(name, true);
            string report = AggContainedPath(projectRoot, AggText(AggField(values, "ReportOutputPath")), UPilotOutputPaths.FlowReports);
            string requestedScreenshot = AggText(AggField(values, "ScreenshotPath"));
            string screenshot = string.IsNullOrWhiteSpace(requestedScreenshot) ? ""
                : AggContainedPath(projectRoot, requestedScreenshot, "");
            AggPut(values, "ReportOutputPath", report); AggPut(values, "ScreenshotPath", screenshot);
            ValidateAggregateRunOptions(values, diagnostics);
            return values;
        }

        internal static FlowRunnerExecutionPolicy CaptureRunnerPolicy(string projectRoot, UPilotFlowProjectSettings settings, int sourceCount)
            => CaptureRunnerPolicy(projectRoot, AggJson(AggregateProjectDefaults(settings)), settings.RunnerContinueOnCaseFailure,
                settings.RunnerContinueOnStepFailure, settings.RunnerDebugOnFailure, sourceCount, settings.RunnerGenerateMarkdown);

        internal static FlowRunnerExecutionPolicy CaptureRunnerPolicy(string projectRoot, string defaultsJson,
            bool continueCases, bool continueSteps, bool debugOnFailure, int sourceCount, bool generateMarkdown = false)
        {
            if (sourceCount < 1 || sourceCount > 1000) throw new ArgumentOutOfRangeException(nameof(sourceCount));
            var defaults = FlowJsonCodec.ParseObject(defaultsJson);
            bool manual = AggBool(defaults, "FailurePauseManual");
            var configuration = FlowJsonCodec.ParseObject("{}").WithAggregateProperty("projectDefaults", defaults);
            var options = FlowJsonCodec.ParseObject(AggJson(AggMap(("runOptions", AggMap(
                ("StopOnFirstFailure", !continueCases), ("ContinueOnStepFailure", continueSteps), ("DebugOnFailure", debugOnFailure),
                ("GenerateSingleReport", generateMarkdown), ("Unattended", !manual), ("PauseTimeoutPolicy", manual ? "manual" : "auto_abort"),
                ("PauseTimeoutMs", AggLong(defaults, "FailurePauseTimeoutMs", 30000)))))));
            var diagnostics = new List<FlowYamlPlanImportDiagnostic>();
            var values = AggregateRunOptions(projectRoot, options, configuration,
                AggJson(AggMap(("batchOffset", 0), ("totalAll", sourceCount))), diagnostics);
            if (diagnostics.Any(item => item.Severity == "error"))
                throw new FormatException(string.Join("; ", diagnostics.Where(item => item.Severity == "error").Select(item => item.Code)));
            return new FlowRunnerExecutionPolicy(AggJson(defaults), AggHash(AggJson(defaults)), AggJson(values), continueCases);
        }

        private static XElement AggregateProfile(FlowYamlAggregatePlanImportRequest request, XElement options,
            XElement configuration, string selectionJson, IFlowStepRegistry registry, List<FlowYamlPlanImportDiagnostic> diagnostics)
        {
            var values = AggregateRunOptions(request.ProjectRoot, options, configuration, selectionJson, diagnostics);
            var defaults = AggField(configuration, "projectDefaults");
            var aliases = registry.Catalog().Where(descriptor => descriptor.stepId.StartsWith("upilot.flow.ui.", StringComparison.Ordinal)
                && descriptor.stepId != "upilot.flow.ui.probe_exists").ToDictionary(
                    descriptor => descriptor.stepId.Substring("upilot.flow.ui.".Length), descriptor => descriptor.stepId, StringComparer.Ordinal);
            aliases["wait"] = FlowYamlPlanImporter.WaitSecondsStepId;
            if (registry.TryGet("sample.flow.custom_login", out _)) aliases["custom_login"] = "sample.flow.custom_login";
            foreach (var pair in AggStringMap(AggField(options, "actionStepIds"))) aliases[pair.Key] = pair.Value;
            return FlowJsonCodec.ParseObject(AggJson(AggMap(("profileRevision", AuthoringProfileRevision),
                ("configurationPolicy", "project-defaults"), ("configurationIdentity", AggHash(AggJson(defaults))),
                ("runOptions", new Dictionary<string, object>()), ("totalBudgetMs", AggLong(options, "totalBudgetMs")),
                ("defaultTimeoutMs", AggLong(values, "DefaultTimeoutMs")), ("cleanupTimeoutMs", AggLong(options, "cleanupTimeoutMs", AggLong(defaults, "CleanupTimeoutMs", FlowTimeoutDefaults.DefaultCleanupMs))),
                ("actionStepIdsJson", AggJson(aliases)), ("probeStepId", AggField(options, "probeStepId")?.Value ?? "upilot.flow.ui.probe_exists"),
                ("fixtureBindingsJson", "[]")))).WithAggregateProperty("runOptions", values);
        }

        private static void ValidateAggregateRunOptions(XElement values, List<FlowYamlPlanImportDiagnostic> diagnostics)
        {
            void Range(string name, int min, int max)
            {
                if (!long.TryParse(AggField(values, name)?.Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long value)
                    || value < min || value > max)
                    diagnostics.Add(AggDiagnostic("FLOW_YAML_OPTION_INVALID", "$options.runOptions." + name,
                        name + " is outside its original typed range.", true));
            }
            if (!new[] { "Debug", "Info", "Warning", "Error", "Exception" }.Contains(AggText(AggField(values, "LogLevel"))))
                diagnostics.Add(AggDiagnostic("FLOW_YAML_OPTION_INVALID", "$options.runOptions.LogLevel", "Invalid Flow log level.", true));
            Range("DefaultTimeoutMs", 1, int.MaxValue); Range("PauseTimeoutMs", 0, int.MaxValue);
            Range("PreStepDelayMs", 0, 60000);
            Range("CaseIndex", 0, int.MaxValue); Range("TotalCases", 0, int.MaxValue);
            string policy = AggText(AggField(values, "PauseTimeoutPolicy"));
            if (policy != "manual" && policy != "auto_abort" && policy != "auto_resume")
                diagnostics.Add(AggDiagnostic("FLOW_YAML_OPTION_INVALID", "$options.runOptions.PauseTimeoutPolicy",
                    "PauseTimeoutPolicy requires manual, auto_abort or auto_resume.", true));
        }

        private static bool AggregateHasMenuLifecycle(FlowFixtureLifecyclePolicy policy)
        {
            if (policy == null) return false;
            bool One(IReadOnlyList<FlowFixtureOperationTemplate> phases, FlowNativeResourceOperation operation, string kind = null) =>
                phases.Count(phase => phase.Resource == FlowNativeResourceKind.UiSession && phase.Operation == operation
                    && (kind == null || AggText(AggField(FlowJsonCodec.ParseObject(phase.ArgumentsJson), "kind")) == kind)) == 1;
            return One(policy.Acquire, FlowNativeResourceOperation.MenuFixtureCreate)
                && One(policy.Release, FlowNativeResourceOperation.MenuFixtureDispose)
                && new[] { "context", "popup" }.All(kind => One(policy.Acquire, FlowNativeResourceOperation.MenuInitialize, kind)
                    && One(policy.Acquire, FlowNativeResourceOperation.MenuSetUp, kind)
                    && One(policy.Release, FlowNativeResourceOperation.MenuTearDown, kind)
                    && One(policy.Release, FlowNativeResourceOperation.MenuShutdown, kind));
        }

        private static FlowYamlPlanFixtureBinding AggregateFixture(AggregateSourceInfo source, XElement options,
            XElement profile, XElement hostSnapshot, int index, XElement defaults)
        {
            var explicitBinding = AggFixture(AggField(options, "fixtureBinding"));
            var values = AggField(profile, "runOptions");
            bool menus = FlowYamlPlanImporter.RequiresOfficialMenuScope(source.Definition,
                AggStringMap(FlowJsonCodec.ParseObject(AggText(AggField(profile, "actionStepIdsJson")))));
            bool official = menus || AggBool(values, "RequireOfficialHost") || AggBool(values, "RequireOfficialPointerDriver");
            bool input = AggBool(values, "RequireInputSystemKeyboardDriver");
            string provider = official ? FlowOfficialUiToolkit.Provider(FlowOfficialUiToolkit.EditorSdk, input)
                : input ? "unity.editor.ui-elements+input-system/1" : "unity.editor.ui-elements/1";
            string session = official ? FlowOfficialUiToolkit.Session(FlowOfficialUiToolkit.EditorSdk, input)
                : input ? "unity.ui-elements+input-system/1" : "unity.ui-elements/1";
            if (explicitBinding != null)
            {
                string requested = explicitBinding.LifecyclePolicy?.ProviderId ?? "";
                bool officialWithInput = FlowOfficialUiToolkit.IsOfficial(requested, explicitBinding.UiSessionProviderId, input: true);
                bool hasOfficial = FlowOfficialUiToolkit.IsOfficial(requested, explicitBinding.UiSessionProviderId) || officialWithInput;
                bool hasInput = (requested == "unity.editor.ui-elements+input-system/1" && explicitBinding.UiSessionProviderId == "unity.ui-elements+input-system/1")
                    || officialWithInput;
                if (official && !hasOfficial || input && !hasInput)
                    throw new FormatException("FLOW_YAML_FIXTURE_REQUIREMENT_CONFLICT");
                if (menus && !AggregateHasMenuLifecycle(explicitBinding.LifecyclePolicy))
                    throw new FormatException("FLOW_YAML_MENU_FIXTURE_SCOPE_CONFLICT");
                return explicitBinding;
            }
            var host = source.Definition?.Fixture.HostWindow;
            if (host == null)
            {
                if (official || input) throw new FormatException("FLOW_YAML_REQUIRED_FIXTURE_SCOPE_MISSING");
                return null;
            }
            var acquire = new List<FlowFixtureOperationTemplate> { new("baseline", FlowNativeResourceKind.Host, FlowNativeResourceOperation.Prepare, "{}") };
            var handles = AggField(hostSnapshot, "handles").Elements().Select(value => value.Value).ToArray();
            for (int close = 0; close < handles.Length; close++) acquire.Add(new FlowFixtureOperationTemplate("close-frozen-" + close,
                FlowNativeResourceKind.Host, FlowNativeResourceOperation.CloseFrozen, AggJson(AggMap(("windowHandle", handles[close])))));
            acquire.Add(new FlowFixtureOperationTemplate("create-host", FlowNativeResourceKind.Host, FlowNativeResourceOperation.Create, "{}"));
            acquire.Add(new FlowFixtureOperationTemplate("show-host", FlowNativeResourceKind.Host, FlowNativeResourceOperation.Show, "{}"));
            // A visible fixture does not imply a focus-dependent action. Input Steps
            // acquire and verify their exact receiver under their own bounded budget.
            acquire.Add(new FlowFixtureOperationTemplate("create-session", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Create, "{}"));
            if (input)
            {
                acquire.Add(new FlowFixtureOperationTemplate("input-setup", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.InputSetUp, "{}"));
                acquire.Add(new FlowFixtureOperationTemplate("keyboard-create", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.CreateDevices, "{\"device\":\"keyboard\"}"));
                acquire.Add(new FlowFixtureOperationTemplate("mouse-create", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.CreateDevices, "{\"device\":\"mouse\"}"));
            }
            if (official) acquire.Add(new FlowFixtureOperationTemplate("event-setup", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.EventSetUp, "{}"));
            acquire.Add(new FlowFixtureOperationTemplate("bind-session", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Bind, "{}"));
            if (official) acquire.Add(new FlowFixtureOperationTemplate("frame-update", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.FrameUpdate, "{}"));
            if (menus)
            {
                acquire.Add(new FlowFixtureOperationTemplate("menu-create", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.MenuFixtureCreate, "{}"));
                foreach (string kind in new[] { "context", "popup" })
                    acquire.Add(new FlowFixtureOperationTemplate("menu-initialize-" + kind, FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.MenuInitialize, AggJson(AggMap(("kind", kind)))));
                foreach (string kind in new[] { "context", "popup" })
                    acquire.Add(new FlowFixtureOperationTemplate("menu-setup-" + kind, FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.MenuSetUp, AggJson(AggMap(("kind", kind)))));
            }
            acquire.Add(new FlowFixtureOperationTemplate("observe-session", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Observe, "{}"));
            var release = new List<FlowFixtureOperationTemplate>();
            if (menus)
            {
                foreach (string kind in new[] { "popup", "context" })
                    release.Add(new FlowFixtureOperationTemplate("menu-teardown-" + kind, FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.MenuTearDown, AggJson(AggMap(("kind", kind)))));
                foreach (string kind in new[] { "popup", "context" })
                    release.Add(new FlowFixtureOperationTemplate("menu-shutdown-" + kind, FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.MenuShutdown, AggJson(AggMap(("kind", kind)))));
                release.Add(new FlowFixtureOperationTemplate("menu-dispose", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.MenuFixtureDispose, "{}"));
            }
            release.Add(new FlowFixtureOperationTemplate("detach-session", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Detach, "{}"));
            if (official) release.Add(new FlowFixtureOperationTemplate("event-teardown", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.EventTearDown, "{}"));
            if (input)
            {
                release.Add(new FlowFixtureOperationTemplate("mouse-destroy", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.DestroyDevices, "{\"device\":\"mouse\"}"));
                release.Add(new FlowFixtureOperationTemplate("keyboard-destroy", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.DestroyDevices, "{\"device\":\"keyboard\"}"));
                release.Add(new FlowFixtureOperationTemplate("input-teardown", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.InputTearDown, "{}"));
            }
            release.Add(new FlowFixtureOperationTemplate("dispose-session", FlowNativeResourceKind.UiSession, FlowNativeResourceOperation.Dispose, "{}"));
            release.Add(new FlowFixtureOperationTemplate("close-owned-host", FlowNativeResourceKind.Host, FlowNativeResourceOperation.CloseOwned, "{}"));
            return new FlowYamlPlanFixtureBinding("yaml-host", new FlowFixtureHost(host.Type,
                host.ReopenIfOpen ? "ReopenFrozenMatches" : "CreateOwned", "CloseOwned", null), session,
                // Fixed acquisition/release budgets include every durable lifecycle phase commit.
                "{\"type\":\"object\",\"properties\":{},\"additionalProperties\":false}", "{}", AggLong(defaults, "FixtureAcquireMs", 30000), AggLong(defaults, "FixtureReleaseMs", 30000),
                new FlowFixtureLifecyclePolicy(1, provider, acquire, release));
        }
    }

    internal static class FlowYamlAggregateXmlExtensions
    {
        internal static XElement WithAggregateProperty(this XElement value, string name, XElement property)
        { FlowJsonCodec.SetProperty(value, name, new XElement(property)); return value; }
    }
}
