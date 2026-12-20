using System.Collections.Generic;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow
{
    public sealed class UPilotFlowReportingAndCliTests
    {
        [Test]
        public void MarkdownReporter_PreservesNativeRowsAndOutcomeDimensions()
        {
            string reportRoot = CreateTempDirectory();
            try
            {
                var suite = new FlowStepSuiteRun { suiteRunId = "suite-export", operationId = "operation-export",
                    terminal = true, status = "Failed", businessOutcome = "Passed", cleanupOutcome = "Unverified",
                    evidenceOutcome = "Verified", reportOutcome = "Written", caseRuns = new[] {
                        new FlowStepSuiteCaseResult { caseId = "case", rowId = "row-a", caseInstanceId = "case-a", runId = "run-a", status = "Succeeded" },
                        new FlowStepSuiteCaseResult { caseId = "case", rowId = "row-b", caseInstanceId = "case-b", runId = "run-b", status = "Failed" } } };
                string json = FlowPlanBuilder.Json(FlowPlanBuilder.Object(("ok", true), ("started", true), ("terminal", true),
                    ("suiteRunId", suite.suiteRunId), ("operationId", suite.operationId), ("status", suite.status),
                    ("domain", FlowJsonCodec.ParseObject(UnityEngine.JsonUtility.ToJson(suite)))));
                var result = FlowRunResult.FromTerminalJson(json, reportRoot);
                new MarkdownReporter(new ReporterOptions { ReportRootPath = reportRoot, SuiteName = "native" }).WriteSuiteReport(result);
                new UPilotFlowReportService().WriteArtifactManifest(reportRoot);
                Assert.That(File.ReadAllText(Path.Combine(reportRoot, "Cases", "suite-native.json")), Is.EqualTo(json));
                string markdown = File.ReadAllText(Path.Combine(reportRoot, "full_reports.md"));
                Assert.That(markdown, Does.Contain("row-a").And.Contain("row-b"));
                Assert.That(markdown, Does.Contain("Business: Passed; Cleanup: Unverified; Evidence: Verified; Report: Written"));
                Assert.That(result.ExitCode, Is.EqualTo(1));
                FlowJsonCodec.ValidateArtifactJson(File.ReadAllText(Path.Combine(reportRoot, "Artifacts", "artifacts.json")));
            }
            finally { Directory.Delete(reportRoot, true); }
        }

        [Test]
        public void CommandLineParser_ToFlowRunOptions_MapsStrictFlags()
        {
            UPilotFlowProjectSettings settings = UPilotFlowProjectSettings.instance;
            int previousDelay = settings.PreStepDelayMs;
            try
            {
                settings.PreStepDelayMs = 0;
                CliOptions cliOptions = new CommandLineOptionsParser().Parse(new[]
                {
                    "Unity.exe",
                    "-upilotFlow.requireOfficialHost", "true",
                    "-upilotFlow.requireOfficialPointerDriver", "true",
                    "-upilotFlow.requireInputSystemKeyboardDriver", "true",
                    "-upilotFlow.preStepDelayMs", "240",
                });

                FlowRunOptions options = new CommandLineOptionsParser().ToFlowRunOptions(cliOptions);

                Assert.That(options.RequireOfficialHost, Is.True);
                Assert.That(options.RequireOfficialPointerDriver, Is.True);
                Assert.That(options.RequireInputSystemKeyboardDriver, Is.True);
                Assert.That(options.PreStepDelayMs, Is.EqualTo(240));
            }
            finally
            {
                settings.PreStepDelayMs = previousDelay;
            }
        }

        [Test]
        public void CommandLineParser_RejectsDuplicateArguments()
        {
            string[] args =
            {
                "Unity.exe",
                "-upilotFlow.headed", "true",
                "-upilotFlow.headed", "false",
            };

            UPilotFlowException ex = Assert.Throws<UPilotFlowException>(() => new CommandLineOptionsParser().Parse(args));

            Assert.That(ex.ErrorCode, Is.EqualTo(ErrorCodes.CliArgumentInvalid));
        }

        [Test]
        public void CommandLineParser_ReadsExplicitYamlPath()
        {
            string[] args =
            {
                "Unity.exe",
                "-upilotFlow.yamlPath", "Assets/Examples/Yaml/editor-toolkit-basics.flow.yaml",
            };

            CliOptions options = new CommandLineOptionsParser().Parse(args);

            Assert.That(options.YamlPath, Is.EqualTo("Assets/Examples/Yaml/editor-toolkit-basics.flow.yaml"));
            Assert.That(options.YamlDirectory, Is.Null);
        }

        [Test]
        public void YamlTestCaseFilter_MatchesFileNameAndCaseName()
        {
            Assert.That(YamlTestCaseFilter.Match("editor-*", "Assets/Examples/Yaml/editor-toolkit-basics.flow.yaml", "Basic Login"), Is.True);
            Assert.That(YamlTestCaseFilter.Match("*Selectors", "Assets/Examples/Yaml/02-selectors-and-assertions.flow.yaml", "Assertions And Selectors"), Is.True);
            Assert.That(YamlTestCaseFilter.Match("NoMatch*", "Assets/Examples/Yaml/editor-toolkit-basics.flow.yaml", "Basic Login"), Is.False);
        }

        [Test]
        public void CommandLineParser_ExplicitArgumentsOverrideCurrentEnvironment()
        {
            var environment = new Dictionary<string, string>
            {
                ["UPILOT_FLOW_HEADED"] = "false",
                ["UPILOT_FLOW_REPORT_PATH"] = "Env",
                ["UPILOT_FLOW_DEFAULT_TIMEOUT_MS"] = "2000",
            };
            var options = new CommandLineOptionsParser().Parse(new[] { "Unity.exe", "-upilotFlow.headed", "true", "-upilotFlow.reportPath", "Cli" }, environment);
            Assert.That(options.Headed, Is.True);
            Assert.That(options.ReportPath, Is.EqualTo("Cli"));
            Assert.That(options.DefaultTimeoutMs, Is.EqualTo(2000));
        }

        [Test]
        public void ReportPaths_SanitizeNamesAndPreserveArtifactLayout()
        {
            var builder = new ReportPathBuilder();
            string root = CreateTempDirectory();
            try
            {
                string screenshot = builder.BuildScreenshotPath(root, "Case/Name", 5, "tag");
                Assert.That(Path.GetDirectoryName(screenshot), Is.EqualTo(root));
                Assert.That(Path.GetFileName(screenshot), Does.Match(@"^Case_Name-005-tag-\d{14}\.png$"));

                string md = builder.BuildCaseMarkdownPath(root, "Case|Name");
                Assert.That(md, Is.EqualTo(Path.Combine(root, "Cases", "Case_Name.md")));
                Assert.That(builder.BuildCaseJsonPath(root, "Case|Name"), Is.EqualTo(Path.Combine(root, "Cases", "Case_Name.json")));

                string suiteMd = builder.BuildSuiteMarkdownPath(root, "Suite");
                Assert.That(suiteMd, Is.EqualTo(Path.Combine(root, "full_reports.md")));
                Assert.That(builder.BuildSuiteJsonPath(root, "Suite|Name"), Is.EqualTo(Path.Combine(root, "Cases", "suite-Suite_Name.json")));
                foreach (string name in new[] { string.Empty, "  ", null })
                {
                    Assert.That(UPilotFlowUtility.SanitizeFileName(name), Is.EqualTo("unnamed"));
                    Assert.That(builder.BuildCaseMarkdownPath(root, name), Is.EqualTo(Path.Combine(root, "Cases", "unnamed.md")));
                    Assert.That(builder.BuildSuiteJsonPath(root, name), Is.EqualTo(Path.Combine(root, "Cases", "suite-report.json")));
                }
                Assert.That(UPilotFlowUtility.SanitizeFileName("a/b|c"), Is.EqualTo("a_b_c"));
                string invalid = new string(Path.GetInvalidFileNameChars());
                Assert.That(UPilotFlowUtility.SanitizeFileName("a" + invalid + "z"), Is.EqualTo("a" + new string('_', invalid.Length) + "z"));
                Assert.That(Path.GetFileName(builder.BuildScreenshotPath(root, null, 0, "tag/bad")),
                    Does.Match(@"^unnamed-000-tag_bad-\d{14}\.png$"));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        private static string CreateTempDirectory()
        {
            string path = Path.Combine(Path.GetTempPath(), "UPilotFlowTests", System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }
    }
}
