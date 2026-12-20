using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public sealed class UPilotFlowParsingAndPlanningTests
    {
        [Test]
        public void CurrentSchemaPreservesCustomParametersAndRejectsInvalidDefinitions()
        {
            const string yaml = "schemaVersion: 2\nname: Custom\nsteps:\n  - action: custom_login\n    username_selector: '#username-input'\n    button_selector: '#login-button'\n";
            var parser = new YamlTestCaseParser();
            var definition = parser.Parse(yaml, "inline.yaml");
            Assert.That(definition.SchemaVersion, Is.EqualTo(2));
            Assert.That(definition.Steps.Single().Parameters["username_selector"], Is.EqualTo("#username-input"));
            Assert.That(definition.Steps.Single().Parameters["button_selector"], Is.EqualTo("#login-button"));
            foreach (string invalid in new[] { yaml.Replace("schemaVersion: 2\n", ""), yaml.Replace("schemaVersion: 2", "schemaVersion: 1") })
                Assert.Throws<UPilotFlowException>(() => parser.Parse(invalid, "invalid.yaml"));
            Assert.That(Assert.Throws<FormatException>(() => parser.Parse(yaml + "unknownRoot: true\n", "invalid.yaml")).Message, Is.EqualTo("FLOW_YAML_UNKNOWN_FIELD:unknownRoot"));
            var conflict = parser.Parse(yaml, "inline.yaml");
            conflict.Data = new DataSourceDefinition { FromCsv = "a.csv", FromJson = "a.json" };
            Assert.That(Assert.Throws<UPilotFlowException>(() => TestCaseSchemaValidator.Validate(conflict)).ErrorCode, Is.EqualTo(ErrorCodes.TestCaseSchemaInvalid));
            const string loop = "schemaVersion: 2\nname: Invalid\nsteps:\n- action: click\n  repeat_while:\n    condition: {exists: '#target'}\n    steps: [{action: wait, duration: 10ms}]\n";
            Assert.That(Assert.Throws<UPilotFlowException>(() => parser.Parse(loop, "invalid.yaml")).Message, Does.Contain("repeat_while"));
        }

        [Test]
        public void DataSourcesResolveExplicitRelativeCsvJsonAndInlineRows()
        {
            string directory = Path.Combine(Path.GetTempPath(), "upilot-flow-data-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(directory);
            try
            {
                File.WriteAllText(Path.Combine(directory, "rows.csv"), "username,expected\r\nalice,ok\r\n", new UTF8Encoding(true));
                File.WriteAllText(Path.Combine(directory, "rows.json"), "[{\"username\":\"bob\",\"expected\":\"ok\"}]");
                foreach (string format in new[] { "csv", "json" })
                {
                    var definition = new YamlTestCaseParser().Parse("schemaVersion: 2\nname: Data\ndata:\n  from_" + format + ": rows." + format + "\nsteps: [{action: wait, duration: 10ms}]\n", Path.Combine(directory, "case.yaml"));
                    var rows = TestDataResolver.ResolveRows(definition);
                    Assert.That(rows, Has.Count.EqualTo(1));
                    Assert.That(rows[0]["username"], Is.EqualTo(format == "csv" ? "alice" : "bob"));
                    Assert.That(rows[0]["expected"], Is.EqualTo("ok"));
                    Assert.That(rows[0].ContainsKey("\ufeffusername"), Is.False);
                }
                var inline = new YamlTestCaseParser().Parse("schemaVersion: 2\nname: Inline\ndata:\n  rows: [{role: admin}, {role: guest}]\nsteps: [{action: wait, duration: 10ms}]\n", "inline.yaml");
                Assert.That(TestDataResolver.ResolveRows(inline).Select(row => row["role"]), Is.EqualTo(new[] { "admin", "guest" }));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Test]
        public void LiteralTemplateDurationAndSelectorValidationRemainStrict()
        {
            const string literal = "@#$% \"quoted\" \\path\n下一行";
            var variables = new Dictionary<string, string> { ["username"] = literal };
            Assert.That(TemplateRenderer.Render("Hello {{ username }} / {{username}}", variables, "step"), Is.EqualTo("Hello " + literal + " / " + literal));
            Assert.That(Assert.Throws<UPilotFlowException>(() => TemplateRenderer.Render("{{ missing }}", variables, "step")).ErrorCode, Is.EqualTo(ErrorCodes.TestDataVariableMissing));
            Assert.That(DurationParser.ParseToMilliseconds("50ms", "step"), Is.EqualTo(50));
            Assert.That(DurationParser.ParseToMilliseconds("1.5s", "step"), Is.EqualTo(1500));
            foreach (string invalid in new[] { "-1ms", "600001ms", "1.5x", "" })
                Assert.Throws<UPilotFlowException>(() => DurationParser.ParseToMilliseconds(invalid, "step"));
            var compiler = new SelectorCompiler();
            foreach (string invalid in new[] { "", "#panel > ", "[attr", "[attr]", "# " })
                Assert.Throws<UPilotFlowException>(() => compiler.Compile(invalid), invalid);
        }

        [Test]
        public void SampleAssetsAndRegisteredCustomStepUseCurrentMetadata()
        {
            var aliases = new FlowYamlAliasCatalog();
            foreach (string alias in new[] { "click", "execute_command", "validate_command" })
                Assert.That(aliases.HasAction(alias), Is.True);
            Assert.That(aliases.HasAction("custom_login"), Is.False);
            var custom = new FlowStepDiscovery().Catalog().Single(item => item.stepId == "sample.flow.custom_login");
            Assert.That(custom.typeIdentity, Is.EqualTo(typeof(SampleFlowCustomLoginStep).AssemblyQualifiedName));
            Assert.That(custom.metadata.argumentEncoding, Is.EqualTo("json"));
            Assert.That(typeof(IFlowPhaseContinuationStep).IsAssignableFrom(typeof(SampleFlowCustomLoginStep)), Is.True);
            foreach (string asset in new[] { "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/UI/Uxml/SampleLoginWindow.uxml", "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/UI/Uxml/SampleInteractionWindow.uxml" })
                Assert.That(AssetDatabase.LoadAssetAtPath<VisualTreeAsset>(asset), Is.Not.Null, asset);
            foreach (string asset in new[] { "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/UI/Uss/SampleLoginWindow.uss", "Packages/io.github.codingriver.upilot.tests/Tests/Fixtures/Assets/UI/Uss/SampleInteractionWindow.uss" })
                Assert.That(AssetDatabase.LoadAssetAtPath<StyleSheet>(asset), Is.Not.Null, asset);
        }
    }
}
