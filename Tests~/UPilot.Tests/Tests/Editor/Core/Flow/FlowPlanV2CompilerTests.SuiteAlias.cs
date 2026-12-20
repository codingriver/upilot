using System.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowPlanV2CompilerTests
    {
        [Test]
        public void SuiteAliasKeepsCanonicalHashDefaultsBindingsAndRoundTrip()
        {
            string old = Request(Sequence("normal", Action("action", ",\"bindings\":{\"enabled\":{\"input\":{\"name\":\"enabled\"}}}")),
                caseExtra: ",\"parametersSchema\":{\"type\":\"object\",\"properties\":{\"enabled\":{\"type\":\"boolean\"}}},\"parameterDefaults\":{\"enabled\":true}");
            var legacy = Compile(old); var suite = Compile(old.Replace("\"selection\":", "\"suite\":"));
            Assert.That(legacy.Ok, Is.True, string.Join(";", legacy.Diagnostics.Select(d => d.Message)));
            Assert.That(suite.Ok, Is.True, string.Join(";", suite.Diagnostics.Select(d => d.Message)));
            Assert.That(suite.Plan.CanonicalJson, Is.EqualTo(legacy.Plan.CanonicalJson));
            Assert.That(suite.Plan.PlanHash, Is.EqualTo(legacy.Plan.PlanHash));
            Assert.That(suite.Plan.Suite.Selection.Single().InputsJson, Is.EqualTo("{\"enabled\":true}"));
            var restored = new FlowCompiledPlanReader().Read(suite.Plan.CanonicalJson, suite.Plan.HashFormat, suite.Plan.PlanHash);
            Assert.That(restored.Ok, Is.True);
            Assert.That(restored.Plan.Suite.Selection.Single().SelectionId, Is.EqualTo("row"));
        }

        [TestCase("suite", "null", "FLOW_ARRAY_REQUIRED")]
        [TestCase("suite", "[]", "FLOW_SELECTION_EMPTY")]
        [TestCase("selection", "null", "FLOW_ARRAY_REQUIRED")]
        [TestCase("selection", "{}", "FLOW_ARRAY_REQUIRED")]
        [TestCase("selection", "[]", "FLOW_SELECTION_EMPTY")]
        public void SuiteAliasRejectsInvalidArraysAtAuthoredField(string field, string value, string code)
        {
            var root = FlowJsonCodec.ParseObject(Request(Sequence("normal")));
            FlowJsonSchema.Property(root, "selection").Remove();
            FlowJsonCodec.SetProperty(root, field, FlowJsonCodec.ParseJson(value));
            var result = Compile(FlowJsonCodec.WriteJson(root));
            Rejected(result, code);
            Assert.That(result.Diagnostics.Last().Path, Is.EqualTo(field));
            Assert.That(result.Diagnostics.Last().Stage, Is.EqualTo("definition"));
        }

        private static string GroupedSuite(string arraySource, string groupJson)
        {
            var root = FlowJsonCodec.ParseObject(arraySource);
            var rows = FlowJsonSchema.Property(root, "selection");
            var suite = FlowJsonCodec.ParseObject("{\"group\":" + groupJson + "}");
            FlowJsonCodec.SetProperty(suite, "items", new System.Xml.Linq.XElement(rows));
            rows.Remove();
            FlowJsonCodec.SetProperty(root, "suite", suite);
            return FlowJsonCodec.WriteJson(root);
        }

        [TestCase("0", "未定级")]
        [TestCase("1", "仅全量")]
        [TestCase("999", "仅全量")]
        [TestCase("1000", "回归")]
        [TestCase("1999", "回归")]
        [TestCase("2000", "冒烟")]
        [TestCase("2147483647", "冒烟")]
        [TestCase("null", null)]
        [TestCase("false", null)]
        [TestCase("\"2000\"", null)]
        [TestCase("2000.5", null)]
        [TestCase("-1", null)]
        [TestCase("2147483648", null)]
        public void SelectionTierIsStrictAuthoredMetadata(string json, string label)
        {
            string source = GroupedSuite(Request(Sequence("normal")), "\"Group\"");
            var root = FlowJsonCodec.ParseObject(source);
            var row = FlowSuiteSource.Read(root, out _).Elements().Single();
            FlowJsonCodec.SetProperty(row, "tier", FlowJsonCodec.ParseJson(json));
            var result = Compile(FlowJsonCodec.WriteJson(root));
            if (label == null)
            {
                Rejected(result, "FLOW_SELECTION_TIER_INVALID");
                Assert.That(result.Diagnostics.Last().Path, Is.EqualTo("suite.items[0].tier"));
                return;
            }
            Assert.That(result.Ok, Is.True);
            Assert.That(FlowSuiteSource.TierLabel(FlowSuiteSource.ReadTier(row, "row")), Is.EqualTo(label));
            Assert.That(result.Plan.PlanHash, Is.EqualTo(Compile(source).Plan.PlanHash));
        }

        [Test]
        public void GroupedSuiteMetadataIsNotCompiledExecutionSemantics()
        {
            var source = Request(Sequence("normal"));
            var legacy = Compile(source);
            var grouped = Compile(GroupedSuite(source, "\" 冒烟 Smoke \""));
            Assert.That(legacy.Ok && grouped.Ok, Is.True, string.Join(";", grouped.Diagnostics.Select(d => d.Message)));
            Assert.That(grouped.Plan.CanonicalJson, Is.EqualTo(legacy.Plan.CanonicalJson));
            Assert.That(grouped.Plan.PlanHash, Is.EqualTo(legacy.Plan.PlanHash));
            var root = FlowJsonCodec.ParseObject(GroupedSuite(source, "\" 冒烟 Smoke \""));
            FlowSuiteSource.Read(root, out var path, out var group, required: true);
            Assert.That(path, Is.EqualTo("suite.items"));
            Assert.That(group, Is.EqualTo("冒烟 Smoke"));
            Assert.That(FlowSuiteSource.CanonicalRowPath("suite.items[1].inputs.value", path), Is.EqualTo("selection[1].inputs.value"));
        }

        [TestCase("null")]
        [TestCase("[]")]
        [TestCase("42")]
        [TestCase("\"Smoke/Debug\"")]
        [TestCase("\"冒烟🚀\"")]
        public void GroupedSuiteRejectsMalformedGroupAtAuthoredPath(string value)
        {
            var result = Compile(GroupedSuite(Request(Sequence("normal")), value));
            Rejected(result, "FLOW_SUITE_GROUP_INVALID");
            Assert.That(result.Diagnostics.Last().Path, Is.EqualTo("suite.group"));
        }

        [TestCase("{}", "FLOW_ARRAY_REQUIRED", "suite.items")]
        [TestCase("{\"items\":[]}", "FLOW_SELECTION_EMPTY", "suite.items")]
        [TestCase("{\"items\":[{\"selectionId\":\"row\",\"caseId\":\"missing\",\"inputs\":{}}]}", "FLOW_CASE_NOT_FOUND", "suite.items[0].caseId")]
        public void GroupedSuiteKeepsItsAuthoredArrayAndRowDiagnostics(string suite, string code, string path)
        {
            var root = FlowJsonCodec.ParseObject(Request(Sequence("normal")));
            FlowJsonSchema.Property(root, "selection").Remove();
            FlowJsonCodec.SetProperty(root, "suite", FlowJsonCodec.ParseObject(suite));
            var result = Compile(FlowJsonCodec.WriteJson(root));
            Rejected(result, code);
            Assert.That(result.Diagnostics.Last().Path, Is.EqualTo(path));
        }

        [TestCase("null")]
        [TestCase("[]")]
        [TestCase("{\"group\":\"冒烟\",\"items\":[]}")]
        [TestCase("[{\"selectionId\":\"row\",\"caseId\":\"case\",\"inputs\":{}}]")]
        public void SuiteAliasRejectsBothDeclarationsRegardlessOfValue(string value)
        {
            var result = Compile(Request(Sequence("normal")).Insert(1, "\"suite\":" + value + ","));
            Rejected(result, "FLOW_SUITE_ALIAS_CONFLICT");
            Assert.That(result.Diagnostics.Last().Path, Is.EqualTo("suite"));
        }

        [Test]
        public void SuiteAliasRequiresAnExecutionList()
        {
            var root = FlowJsonCodec.ParseObject(Request(Sequence("normal")));
            FlowJsonSchema.Property(root, "selection").Remove();
            Rejected(Compile(FlowJsonCodec.WriteJson(root)), "FLOW_SUITE_REQUIRED");
        }

        [TestCase("suite")]
        [TestCase("selection")]
        public void SuiteAliasReportsRowErrorsUsingAuthoredPaths(string field)
        {
            string source = Request(Sequence("normal")).Replace("\"selection\":", "\"" + field + "\":");
            var root = FlowJsonCodec.ParseObject(source);
            var rows = FlowJsonSchema.Property(root, field);
            rows.Add(new System.Xml.Linq.XElement(rows.Elements().Single()));
            var duplicate = Compile(FlowJsonCodec.WriteJson(root));
            Rejected(duplicate, "FLOW_SELECTION_DUPLICATE");
            Assert.That(duplicate.Diagnostics.Last().Path, Is.EqualTo(field + "[1].selectionId"));
            rows.Elements().Last().Remove();
            FlowJsonCodec.SetProperty(rows.Elements().Single(), "caseId", FlowJsonCodec.ParseJson("\"missing\""));
            var unknown = Compile(FlowJsonCodec.WriteJson(root));
            Rejected(unknown, "FLOW_CASE_NOT_FOUND");
            Assert.That(unknown.Diagnostics.Last().Path, Is.EqualTo(field + "[0].caseId"));
            FlowJsonCodec.SetProperty(rows.Elements().Single(), "caseId", FlowJsonCodec.ParseJson("\"case\""));
            FlowJsonCodec.SetProperty(rows.Elements().Single(), "subtitle", FlowJsonCodec.ParseJson("42"));
            var subtitle = Compile(FlowJsonCodec.WriteJson(root));
            Rejected(subtitle, "FLOW_STRING_REQUIRED");
            Assert.That(subtitle.Diagnostics.Last().Path, Is.EqualTo(field + "[0].subtitle"));
        }
    }
}
