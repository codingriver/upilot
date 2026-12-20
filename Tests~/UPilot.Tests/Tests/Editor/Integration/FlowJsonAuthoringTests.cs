using System;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests
{
    /// <summary>Pure authoring contracts; no project Step, Editor mutation or alternate executor.</summary>
    public sealed class FlowJsonAuthoringTests
    {
        [TestCase("{\"a\":1,\"a\":2}")]
        [TestCase("{\"a\":NaN}")]
        [TestCase("{\"a\":Infinity}")]
        [TestCase("{\"a\":1,}")]
        [TestCase("{'a':1}")]
        [TestCase("{a:1}")]
        [TestCase("/*comment*/{}")]
        [TestCase("{}{}")]
        [TestCase("[]")]
        public void RejectsNonNativeGrammar(string json) => Assert.Throws<FormatException>(() => FlowArgumentReader.Read(json));

        [TestCase("{\"i\":1.0}")]
        [TestCase("{\"i\":1e0}")]
        [TestCase("{\"i\":9223372036854775808}")]
        [TestCase("{\"i\":\"1\"}")]
        [TestCase("{\"i\":null}")]
        [TestCase("{\"b\":\"true\"}")]
        [TestCase("{\"n\":1e999}")]
        [TestCase("{\"unknown\":1}")]
        [TestCase("{\"items\":[1.5]}")]
        [TestCase("{\"items\":[null]}")]
        [TestCase("{\"items\":[1,2,3]}")]
        [TestCase("{\"text\":\"other\"}")]
        public void StrictTypesNullUnknownAndArrayLimitsAreShared(string json)
        {
            var schema = new FlowArgumentSchema().Integer("i").Boolean("b").Number("n")
                .IntegerArray("items", maxItems: 2).String("text", allowed: new[] { "yes", "no" });
            Assert.Throws<FormatException>(() => schema.Read(json));
        }
        [Test] public void Int64AndBoundsRemainExactAboveBinary64Precision()
        {
            var schema = new FlowArgumentSchema().Integer("i", min: 9007199254740993, max: 9007199254740993);
            Assert.That(schema.Read("{\"i\":9007199254740993}").Integer("i"), Is.EqualTo(9007199254740993L));
            foreach (long value in new[] { 9007199254740992L, 9007199254740994L })
                Assert.Throws<FormatException>(() => schema.Read("{\"i\":" + value + "}"));
            Assert.That(new FlowArgumentSchema().Integer("i").Read("{\"i\":-9223372036854775808}").Integer("i"), Is.EqualTo(long.MinValue));
            Assert.That(new FlowArgumentSchema().Integer("i").Read("{\"i\":9223372036854775807}").Integer("i"), Is.EqualTo(long.MaxValue));
        }
        [Test] public void MissingDefaultsAndExplicitNullAreDifferent()
        {
            var schema = new FlowArgumentSchema().Integer("i", 7).Boolean("b", true).String("s", "default")
                .Number("n", .25).IntegerArray("items", new long[] { 1, 2 }).StringArray("tags", new[] { "a" });
            var value = schema.Read("{}");
            Assert.That(value.Contains("i"), Is.False); Assert.That(value.Integer("i"), Is.EqualTo(7));
            Assert.That(value.Boolean("b"), Is.True); Assert.That(value.String("s"), Is.EqualTo("default"));
            Assert.That(value.Number("n"), Is.EqualTo(.25)); Assert.That(value.Integers("items"), Is.EqualTo(new long[] { 1, 2 }));
            Assert.That(value.Strings("tags"), Is.EqualTo(new[] { "a" }));
            var raw = FlowArgumentReader.Read("{\"i\":null}");
            Assert.That(raw.Contains("i") && raw.IsNull("i"), Is.True);
            Assert.Throws<FormatException>(() => raw.Integer("i", 7));
            Assert.Throws<FormatException>(() => schema.Read("{\"i\":null}"));
            Assert.Throws<FormatException>(() => new FlowArgumentSchema().Integer("required", 1, required: true).Read("{}"));
        }
        [Test] public void ConsumerIntegerBoundsAndNonfiniteDefaultsAreRejected()
        {
            var schema = new FlowArgumentSchema().Integer("levelId", 1, 1, uint.MaxValue);
            Assert.Throws<FormatException>(() => schema.Read("{\"levelId\":4294967296}"));
            Assert.Throws<ArgumentException>(() => new FlowArgumentSchema().Number("n", double.NaN));
            Assert.Throws<FormatException>(() => FlowArgumentReader.Read("{}").Number("n", double.PositiveInfinity));
        }
        [Test] public void MergeIsTypedAndFrozenAndBindingsCanSupplyRequiredValues()
        {
            var schema = new FlowArgumentSchema().Integer("i", required: true).StringArray("tags", new[] { "a" });
            var merged = FlowArgumentReader.Merge("{}", "{\"i\":2}", schema);
            Assert.That(merged.Integer("i"), Is.EqualTo(2));
            schema.Boolean("later");
            var tags = merged.Strings("tags"); tags[0] = "changed";
            Assert.That(merged.Strings("tags"), Is.EqualTo(new[] { "a" }));
            Assert.That(merged.Contains("later"), Is.False);
            Assert.Throws<FormatException>(() => FlowArgumentReader.Merge("{\"i\":\"wrong\"}", "{\"i\":2}", schema));
            Assert.Throws<FormatException>(() => FlowArgumentReader.Merge("{}", "{\"i\":null}", schema));
        }
        [Test] public void LimitsApplyBeforeParsingAndToMergedPayload()
        {
            Assert.Throws<FormatException>(() => FlowArgumentReader.Read("{\"s\":\"12345\"}", maxLength: 8));
            Assert.DoesNotThrow(() => FlowArgumentReader.Read("{\"a\":[1]}", maxDepth: 2));
            Assert.Throws<FormatException>(() => FlowArgumentReader.Read("{\"a\":[[1]]}", maxDepth: 2));
            Assert.DoesNotThrow(() => FlowArgumentReader.Read("{\"s\":\"[[[[[\"}", maxDepth: 1));
            var schema = new FlowArgumentSchema().String("a").String("b");
            Assert.Throws<FormatException>(() => FlowArgumentReader.Merge("{\"a\":\"12345\"}", "{\"b\":\"12345\"}", schema, maxLength: 18));
        }
        [Test] public void MetadataAndReaderUseTheSameConstraintDeclaration()
        {
            var schema = new FlowArgumentSchema().Integer("i", 1, 1, 2).Number("n", .5, .1, 1)
                .String("s", "yes", 2, 3, allowed: new[] { "yes", "no" }).IntegerArray("items", minItems: 1, maxItems: 2);
            var services = FlowAuthoringServices.Definitions;
            var metadata = services.ParseSchema(schema.ToJson());
            foreach (string json in new[] { "{\"i\":0}", "{\"n\":1.01}", "{\"s\":\"y\"}", "{\"items\":[]}", "{\"items\":[1,2,3]}" })
            {
                Assert.Throws<FormatException>(() => services.ValidateSchema(services.ParseJson(json), metadata), json);
                Assert.Throws<FormatException>(() => schema.Read(json), json);
            }
            Assert.Throws<ArgumentException>(() => new FlowArgumentSchema().Integer("i", min: 2, max: 1));
            Assert.Throws<FormatException>(() => new FlowArgumentSchema().Integer("i", 3, 1, 2));
            Assert.Throws<FormatException>(() => new FlowArgumentSchema().String("s", "no", allowed: new[] { "yes" }));
        }
        private sealed class Fixture : FlowJsonStepBase
        {
            internal int Begins;
            protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().Boolean("enabled", true);
            protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Boolean("ok").Number("n");
            protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments) { Begins++; Succeed(); }
            internal void EmitJson(string key, string json) => OutputJson(null, key, json);
            internal void EmitNumber(double value) => Output(null, "n", value);
        }
        [Test] public void InvalidOutputsFailBeforeExecutorPublication()
        {
            var fixture = new Fixture();
            Assert.That(Assert.Throws<FlowStepException>(() => fixture.EmitJson("missing", "true")).Code, Is.EqualTo("FLOW_OUTPUT_UNDECLARED"));
            Assert.Throws<FormatException>(() => fixture.EmitJson("ok", "\"true\""));
            Assert.Throws<FormatException>(() => fixture.EmitNumber(double.NaN));
        }
        [Test] public void AdapterStaticCallbacksArePureAndForeignPhasesCannotRunBusiness()
        {
            var step = new Fixture();
            StringAssert.Contains("\"ok\":true", step.Validate("r", "i", "{}", "{}"));
            StringAssert.Contains("FLOW_ARGUMENT_INVALID", step.Validate("r", "i", "{}", "{\"enabled\":null}"));
            var metadata = step.DescribeMetadata();
            Assert.That(metadata.argumentEncoding, Is.EqualTo("json")); Assert.That(metadata.supportsBoundInputs, Is.True);
            Assert.That(metadata.recoverySupport, Is.EqualTo("unsupported"));
            Assert.Throws<InvalidOperationException>(() => step.ExecuteCommittedPhase(new FlowCommittedPhase("r", "op", "i", "o", "t", "begin",
                FlowPhasePurpose.Business, "flow.json.begin", "{}", "{}", "{}", 1)));
            Assert.That(step.Begins, Is.Zero);
            StringAssert.Contains("Succeeded", step.Cleanup("r", "i", "{}", "{}"));
            StringAssert.Contains("Unsupported", step.Restore("r", "i", "{}", "{}"));
        }
        private sealed class RequiredFixture : FlowJsonStepBase
        {
            protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().Integer("i", required: true);
            protected override void Begin(FlowCommittedPhase phase, FlowArgumentReader arguments) => Succeed();
        }
        [Test] public void RequiredStaticArgumentsDoNotAlsoRequireDuplicateBindings()
        {
            var fixture = new RequiredFixture();
            var metadata = fixture.DescribeMetadata();
            var services = FlowAuthoringServices.Definitions;
            Assert.Throws<FormatException>(() => services.ValidateSchema(services.ParseJson("{}"), services.ParseSchema(metadata.argumentSchema)));
            Assert.DoesNotThrow(() => services.ValidateSchema(services.ParseJson("{}"), services.ParseSchema(metadata.inputSchema)));
            StringAssert.Contains("FLOW_ARGUMENT_INVALID", fixture.Validate("r", "i", "{}", "{}"));
            StringAssert.Contains("\"ok\":true", fixture.Validate("r", "i", "{}", "{\"i\":1}"));
            Assert.Throws<FormatException>(() => services.ValidateSchema(services.ParseJson("{\"i\":\"1\"}"), services.ParseSchema(metadata.inputSchema)));
        }
        [Test] public void ServiceFacadeUsesExistingBinding()
        {
            Assert.That(FlowAuthoringServices.Definitions, Is.SameAs(FlowServiceBinding.DefinitionServices));
            Assert.That(FlowAuthoringServices.YamlPlanImport, Is.SameAs(FlowServiceBinding.RequireService<IFlowYamlPlanImportService>()));
            Assert.Throws<ArgumentNullException>(() => FlowAuthoringServices.PrepareYaml(null, null));
        }
    }
}
