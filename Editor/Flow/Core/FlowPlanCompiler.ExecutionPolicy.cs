using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowPlanCompiler
    {
        private sealed partial class Compilation
        {
            private static void ExecutionFields(XElement value, string path, params string[] fields)
            {
                Fields(value, path, fields);
                Require(fields.All(field => Property(value, field) != null) && value.Elements().Count() == fields.Length,
                    "FLOW_EXECUTION_POLICY_INVALID", path, "Every accepted policy field is required.");
            }

            private static FlowExecutionPolicy ExecutionPolicy(XElement value, IReadOnlyList<FlowCaseSelection> selection)
            {
                if (value == null) return null;
                const string path = "executionPolicy";
                ExecutionFields(value, path, "contract", "configurationPolicy", "configurationIdentity", "runOptions", "sourceGroups");
                bool current = Text(Property(value, "contract"), path + ".contract") == FlowExecutionPolicy.Contract;
                Require((current || Text(Property(value, "contract"), path + ".contract") == "upilot.flow.execution-policy/2")
                    && Text(Property(value, "configurationPolicy"), path + ".configurationPolicy") == "project-defaults",
                    "FLOW_EXECUTION_POLICY_INVALID", path, "Unsupported accepted execution policy.");
                string identity = Text(Property(value, "configurationIdentity"), path + ".configurationIdentity");
                Require(identity.Length == 64 && identity.All(c => c >= '0' && c <= '9' || c >= 'a' && c <= 'f'),
                    "FLOW_EXECUTION_POLICY_INVALID", path + ".configurationIdentity", "Expected lowercase configuration SHA256.");
                var options = Property(value, "runOptions");
                ExecutionFields(options, path + ".runOptions", (current ? new[] { "LogLevel" } : System.Array.Empty<string>()).Concat(new[] { "Headed", "DebugOnFailure", "StopOnFirstFailure", "ContinueOnStepFailure", "ScreenshotOnFailure", "RequireOfficialHost", "RequireOfficialPointerDriver", "RequireInputSystemKeyboardDriver", "Unattended", "EnableVerboseLog", "GenerateSingleReport", "DefaultTimeoutMs", "PreStepDelayMs", "PauseTimeoutMs", "CaseIndex", "TotalCases", "ReportOutputPath", "ScreenshotPath", "ExecutionSource", "PauseTimeoutPolicy" }).ToArray());
                var booleans = new Dictionary<string, bool>(StringComparer.Ordinal);
                var integers = new Dictionary<string, int>(StringComparer.Ordinal);
                var strings = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (string field in new[] { "Headed", "DebugOnFailure", "StopOnFirstFailure", "ContinueOnStepFailure", "ScreenshotOnFailure", "RequireOfficialHost", "RequireOfficialPointerDriver", "RequireInputSystemKeyboardDriver", "Unattended", "EnableVerboseLog", "GenerateSingleReport" })
                    Require(Type(Property(options, field)) == "boolean", "FLOW_EXECUTION_POLICY_INVALID", path + ".runOptions." + field, "Expected a boolean.");
                booleans.Add("Headed", Boolean(Property(options, "Headed"), path + ".runOptions.Headed", false));
                booleans.Add("DebugOnFailure", Boolean(Property(options, "DebugOnFailure"), path + ".runOptions.DebugOnFailure", false));
                booleans.Add("StopOnFirstFailure", Boolean(Property(options, "StopOnFirstFailure"), path + ".runOptions.StopOnFirstFailure", false));
                booleans.Add("ContinueOnStepFailure", Boolean(Property(options, "ContinueOnStepFailure"), path + ".runOptions.ContinueOnStepFailure", false));
                booleans.Add("ScreenshotOnFailure", Boolean(Property(options, "ScreenshotOnFailure"), path + ".runOptions.ScreenshotOnFailure", false));
                booleans.Add("RequireOfficialHost", Boolean(Property(options, "RequireOfficialHost"), path + ".runOptions.RequireOfficialHost", false));
                booleans.Add("RequireOfficialPointerDriver", Boolean(Property(options, "RequireOfficialPointerDriver"), path + ".runOptions.RequireOfficialPointerDriver", false));
                booleans.Add("RequireInputSystemKeyboardDriver", Boolean(Property(options, "RequireInputSystemKeyboardDriver"), path + ".runOptions.RequireInputSystemKeyboardDriver", false));
                booleans.Add("Unattended", Boolean(Property(options, "Unattended"), path + ".runOptions.Unattended", false));
                booleans.Add("EnableVerboseLog", Boolean(Property(options, "EnableVerboseLog"), path + ".runOptions.EnableVerboseLog", false));
                booleans.Add("GenerateSingleReport", Boolean(Property(options, "GenerateSingleReport"), path + ".runOptions.GenerateSingleReport", false));
                integers.Add("DefaultTimeoutMs", (int)Integer(Property(options, "DefaultTimeoutMs"), path + ".runOptions.DefaultTimeoutMs", 1, int.MaxValue));
                integers.Add("PreStepDelayMs", (int)Integer(Property(options, "PreStepDelayMs"), path + ".runOptions.PreStepDelayMs", 0, 60000));
                integers.Add("PauseTimeoutMs", (int)Integer(Property(options, "PauseTimeoutMs"), path + ".runOptions.PauseTimeoutMs", 0, int.MaxValue));
                integers.Add("CaseIndex", (int)Integer(Property(options, "CaseIndex"), path + ".runOptions.CaseIndex", 0, 2147483647));
                integers.Add("TotalCases", (int)Integer(Property(options, "TotalCases"), path + ".runOptions.TotalCases", 0, 2147483647));
                if (current)
                {
                    string level = Text(Property(options, "LogLevel"), path + ".runOptions.LogLevel");
                    Require(new[] { "Debug", "Info", "Warning", "Error", "Exception" }.Contains(level), "FLOW_EXECUTION_POLICY_INVALID", path, "Invalid Flow log level.");
                    strings.Add("LogLevel", level);
                }
                strings.Add("ReportOutputPath", Text(Property(options, "ReportOutputPath"), path + ".runOptions.ReportOutputPath", true));
                strings.Add("ScreenshotPath", Text(Property(options, "ScreenshotPath"), path + ".runOptions.ScreenshotPath", true));
                strings.Add("ExecutionSource", Text(Property(options, "ExecutionSource"), path + ".runOptions.ExecutionSource", true));
                strings.Add("PauseTimeoutPolicy", Text(Property(options, "PauseTimeoutPolicy"), path + ".runOptions.PauseTimeoutPolicy", true));
                Require(new[] { "manual", "auto_abort", "auto_resume" }.Contains(strings["PauseTimeoutPolicy"]),
                    "FLOW_EXECUTION_POLICY_INVALID", path, "The imported pause policy is invalid.");
                Require(!string.IsNullOrWhiteSpace(strings["ReportOutputPath"]),
                    "FLOW_EXECUTION_POLICY_INVALID", path, "The effective report destination must be frozen.");
                var groups = new List<FlowExecutionSourceGroup>();
                var sourceIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var group in Items(Property(value, "sourceGroups"), path + ".sourceGroups", 1, 1000))
                {
                    ExecutionFields(group, path + ".sourceGroups", "sourceId", "selectionIds");
                    string id = Text(Property(group, "sourceId"), path + ".sourceGroups.sourceId");
                    Require(sourceIds.Add(id), "FLOW_EXECUTION_POLICY_INVALID", path + ".sourceGroups", "Source IDs must be unique.");
                    var ids = Items(Property(group, "selectionIds"), path + ".sourceGroups.selectionIds", 1, 4096)
                        .Select(row => Text(row, path + ".sourceGroups.selectionIds")).ToArray();
                    groups.Add(new FlowExecutionSourceGroup(id, ids));
                }
                Require(groups.SelectMany(group => group.SelectionIds).SequenceEqual(selection.Select(row => row.SelectionId), StringComparer.Ordinal),
                    "FLOW_EXECUTION_POLICY_INVALID", path + ".sourceGroups", "Source groups must exactly partition selections in their accepted contiguous order.");
                return new FlowExecutionPolicy("project-defaults", identity,
                    new FlowExecutionSettings(booleans, integers, strings), groups, Json(value));
            }
        }
    }
}
