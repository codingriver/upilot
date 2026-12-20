using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Authored offline; not compiled or executed. These schema fixtures do not claim owner receipts,
    // semantic validity or Restore permission. The companion validator regression uses its real plan.
    public sealed partial class FlowV2PersistenceCodecTests
    {
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private static FlowV2PersistenceCodec Codec() => new();
        private static FlowSuiteCheckpointV2 Document(bool activeChild = true) => new() {
            storageFormatVersion = 2, revision = 0, commitId = null,
            suite = new FlowStepSuiteRun { version = 2, plan = null, acceptanceSnapshot = null },
            acceptedPlan = new FlowAcceptedPlanCheckpoint {
                canonicalJson = "{\"exact\":\"\\u4e2d\"}", hashFormat = FlowCanonicalJson.Format,
                sha256 = FlowCanonicalJson.Hash("{\"exact\":\"\\u4e2d\"}"),
                sourceJson = "{\r\n  \"source\": \"中文\"\r\n}", sourceMapJson = "{ \"original\": true }",
            },
            activeChild = activeChild ? new FlowRunCheckpointV2 {
                storageFormatVersion = 2, header = new FlowStepRun { version = 2, plan = null,
                    steps = { new FlowStepRecord { instanceId = "one", outcome = FlowStepStatus.Running } } },
                control = new FlowControlCheckpoint { storageFormatVersion = 1, frames = Array.Empty<FlowControlFrameCheckpoint>(),
                    abandonments = Array.Empty<FlowControlAbandonmentCheckpoint>() },
                occurrences = Array.Empty<FlowOccurrenceCheckpoint>(), predicateDecisions = Array.Empty<FlowPredicateDecisionCheckpoint>(),
            } : null,
        };
        private static XElement Raw(FlowSuiteCheckpointV2 value = null) => FlowJsonCodec.ParseJson(Codec().SerializeSuiteCheckpoint(value ?? Document(), false));
        private static XElement At(XElement root, string path)
        {
            foreach (string part in path.Split('.')) root = int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out int index)
                ? root.Elements().ElementAt(index) : FlowJsonSchema.Property(root, part);
            Assert.That(root, Is.Not.Null, path); return root;
        }
        private static void Set(XElement root, string path, string json)
        {
            var target = At(root, path); var source = FlowJsonCodec.ParseJson(json);
            target.ReplaceWith(new XElement(target.Name, source.Attributes(), source.Nodes()));
        }
        private static string WithRawToken(XElement root, string path, string token)
        {
            const string quotedMarker = "\"__FLOW_CODEC_RAW_TOKEN_20261028__\"";
            Set(root, path, quotedMarker); string json = FlowCanonicalJson.Write(root);
            Assert.That(json.IndexOf(quotedMarker, StringComparison.Ordinal),
                Is.EqualTo(json.LastIndexOf(quotedMarker, StringComparison.Ordinal)));
            Assert.That(json.Contains(quotedMarker), Is.True);
            // Inject after canonical serialization: 0.0/0e0 and escaped Unicode must reach the
            // production codec exactly, rather than being normalized by a test helper first.
            return json.Replace(quotedMarker, token);
        }
        private static Exception Failure(Action action)
        {
            try { action(); }
            catch (AssertionException) { throw; }
            catch (Exception error) { return error; }
            Assert.Fail("The malformed checkpoint or raw resource boundary was accepted."); return null;
        }
        private static Exception Reject(string json)
        {
            var error = Failure(() => Codec().DeserializeSuiteCheckpoint(json));
            Assert.That(error, Is.InstanceOf<FormatException>().Or.InstanceOf<InvalidDataException>()); return error;
        }
        private static void GuardReject(string json, string category)
        {
            var error = Failure(() => FlowCheckpointJsonPreflight.Validate(json));
            Assert.That(error, Is.InstanceOf<FormatException>().Or.InstanceOf<InvalidDataException>());
            Assert.That(error.Message, Does.StartWith("FLOW_CHECKPOINT_JSON_" + category));
        }
        private static string NullArray(int count) => "[" + string.Join(",", Enumerable.Repeat("null", count)) + "]";
        private static string ObjectMembers(int count) => "{" + string.Join(",", Enumerable.Range(0, count)
            .Select(i => "\"p" + i.ToString(CultureInfo.InvariantCulture) + "\":null")) + "}";





























        [Test]
        public void CurrentDiagnosticFieldsRoundTrip()
        {
            var diagnostic = new FlowDiagnostic {
                code = "ARGUMENT_INVALID", severity = "warning", message = "Invalid argument.",
                subjectId = "step-one", index = 3, argumentPath = "$.timeout", stage = "argumentBusiness",
            };
            var copy = diagnostic.Copy();
            Assert.That(copy.argumentPath, Is.EqualTo(diagnostic.argumentPath));
            Assert.That(copy.stage, Is.EqualTo(diagnostic.stage));
            var document = Document();
            document.activeChild.header.logSummary = new FlowReportLogSummary { diagnostics = new[] { diagnostic } };

            string json = Codec().SerializeSuiteCheckpoint(document, false);
            var raw = FlowJsonCodec.ParseJson(json);
            Assert.That(At(raw, "activeChild.header.logSummary.diagnostics.0.argumentPath").Value,
                Is.EqualTo(diagnostic.argumentPath));
            Assert.That(At(raw, "activeChild.header.logSummary.diagnostics.0.stage").Value,
                Is.EqualTo(diagnostic.stage));
            var restored = Codec().DeserializeSuiteCheckpointUtf8(StrictUtf8.GetBytes(json))
                .activeChild.header.logSummary.diagnostics[0];
            Assert.That(restored.code, Is.EqualTo(diagnostic.code));
            Assert.That(restored.severity, Is.EqualTo(diagnostic.severity));
            Assert.That(restored.message, Is.EqualTo(diagnostic.message));
            Assert.That(restored.subjectId, Is.EqualTo(diagnostic.subjectId));
            Assert.That(restored.index, Is.EqualTo(diagnostic.index));
            Assert.That(restored.argumentPath, Is.EqualTo(diagnostic.argumentPath));
            Assert.That(restored.stage, Is.EqualTo(diagnostic.stage));
        }

        [Test]
        public void LegacyArtifactKeepsWholeFileShapeAndRejectsJournalRanges()
        {
            var document = Document(false);
            var artifact = new FlowReportArtifact { kind = "log", path = "old.log", bytes = 3 };
            document.suite.artifacts = new[] { artifact };
            string original = Codec().SerializeSuiteCheckpoint(document, false);
            var raw = FlowJsonCodec.ParseObject(original);
            var declaration = At(raw, "suite.artifacts.0");
            Assert.That(declaration.Elements().Select(FlowJsonSchema.Name),
                Is.EqualTo(new[] { "bytes", "instanceId", "kind", "path", "projectRelativePath", "sha256" }));
            Assert.That(FlowJsonSchema.Property(At(raw, "suite"), "logLevel"), Is.Null);
            Assert.That(Codec().SerializeSuiteCheckpoint(Codec().DeserializeSuiteCheckpoint(original), false), Is.EqualTo(original));
            declaration.Add(new XElement("offset", new XAttribute("type", "number"), "0"));
            Assert.That(Reject(FlowCanonicalJson.Write(raw)).Message, Does.StartWith("FLOW_CHECKPOINT_JSON_FIELD_SET"));
            artifact.referenceVersion = 1;
            Assert.That(Failure(() => Codec().SerializeSuiteCheckpoint(document, false)).Message, Does.StartWith("FLOW_CHECKPOINT_JSON_VERSION"));
        }

        [Test]
        public void CaseResponsibilityExtensionPreservesLegacyBytesAndRejectsUnknownFields()
        {
            var document = Document(false);
            document.suite.caseRuns = new[] { new FlowStepSuiteCaseResult { runId = "original-case" } };
            string legacy = Codec().SerializeSuiteCheckpoint(document, false);
            Assert.That(legacy, Does.Not.Contain("\"faults\""));
            Assert.That(Codec().SerializeSuiteCheckpoint(Codec().DeserializeSuiteCheckpoint(legacy), false), Is.EqualTo(legacy));
            document.suite.caseRuns[0].executionBlocker = "";
            document.suite.caseRuns[0].faults = new[] { new FlowFailureAttribution { faultId = "Case:original-case:E",
                ownerScope = "Case", ownerId = "original-case", code = "E", message = "failure", phase = "Normal",
                caseRunId = "original-case", stepId = "actual-step", occurrenceId = "original-occurrence" } };
            string current = Codec().SerializeSuiteCheckpoint(document, false);
            var restored = Codec().DeserializeSuiteCheckpoint(current);
            Assert.That(restored.suite.caseRuns[0].faults.Single().stepId, Is.EqualTo("actual-step"));
            Assert.That(Codec().SerializeSuiteCheckpoint(restored, false), Is.EqualTo(current));
            var raw = FlowJsonCodec.ParseObject(current);
            At(raw, "suite.caseRuns.0.faults.0").Add(new XElement("unknown", new XAttribute("type", "string"), "rejected"));
            Reject(FlowCanonicalJson.Write(raw));
        }

        [TestCase("argumentPath")]
        [TestCase("stage")]
        [TestCase("argumentPath stage")]
        public void CodecRejectsDiagnosticMissingCurrentFields(string missingFields)
        {
            var document = Document();
            document.activeChild.header.logSummary = new FlowReportLogSummary {
                diagnostics = new[] { new FlowDiagnostic { code = "ORIGINAL" } },
            };
            var raw = Raw(document);
            foreach (string field in missingFields.Split(' '))
                At(raw, "activeChild.header.logSummary.diagnostics.0." + field).Remove();
            var error = Reject(FlowCanonicalJson.Write(raw));
            Assert.That(error.Message, Does.StartWith("FLOW_CHECKPOINT_JSON_FIELD_SET"));
            Assert.That(error.Message, Does.Contain("diagnostics[0]"));
        }

        [Test]
        public void CodecAcceptsAnExplicitNullActiveChildWithoutInventingOne()
        {
            var copy = Codec().DeserializeSuiteCheckpoint(Codec().SerializeSuiteCheckpoint(Document(false), false));
            Assert.That(copy.activeChild, Is.Null); Assert.That(copy.suite, Is.Not.Null); Assert.That(copy.acceptedPlan, Is.Not.Null);
        }


































    }
}
