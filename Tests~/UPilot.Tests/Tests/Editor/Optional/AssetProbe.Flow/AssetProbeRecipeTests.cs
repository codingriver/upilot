using System;
using System.Linq;
using Codingriver.AssetProbe.Editor;
using CodingRiver.UPilot.AssetProbe;
using CodingRiver.UPilot.Flow;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests.AssetProbe
{
    public sealed class AssetProbeRecipeTests
    {
        [Test] public void AllSevenStepsDeclareFocusAndNoReplay()
        {
            IFlowStepMetadataProvider[] steps = { new AssetProbeSpritePreviewStep(), new AssetProbeSpriteApplyStep(), new AssetProbeTextureImporterPreviewStep(),
                new AssetProbeApplyStep(), new AssetProbeVerifySpriteStep(), new AssetProbeVerifySubassetsStep(), new AssetProbeReportStep() };
            foreach (var step in steps)
            {
                var focus = step.DescribeMetadata().focus; Assert.That(focus, Is.Not.Null, step.GetType().Name);
                Assert.That(focus.osForeground, Is.EqualTo("notRequired")); Assert.That(focus.unityView, Is.EqualTo("notRequired"));
                Assert.That(focus.control, Is.EqualTo("notRequired")); Assert.That(focus.inputPath, Is.Not.Null.And.Not.Empty);
                Assert.That(focus.replayPolicy, Is.EqualTo("none")); Assert.That(focus.recoveryLimit, Is.Zero);
            }
        }
        private static string SpritePlan() => AssetProbeRecipes.BuildPlan("sprite_replace_verify_report", AssetExecutionJson.Write(new AssetSpriteRecipeParameters {
            paths = new[] { "Assets/Explicit.prefab" }, source = new SpriteAssetReference { guid = new string('a', 32), localFileId = "21300000" },
            target = new SpriteAssetReference { guid = new string('b', 32), localFileId = "21300001" } }));
        private static string TexturePlan() => AssetProbeRecipes.BuildPlan("texture_import_verify_report", AssetExecutionJson.Write(new TextureImporterParameters {
            paths = new[] { "Assets/Explicit.png" }, changes = new TextureImporterChanges { setReadWrite = true, readWrite = true } }));
        [TestCase(true)] [TestCase(false)] public void AuthoredRecipePassesOfficialStaticValidation(bool sprite)
        {
            string plan = sprite ? SpritePlan() : TexturePlan();
            var result = FlowAuthoringServices.ParseValue(AssetProbeRecipes.Validate(plan));
            Assert.That(result.Boolean("ok"), Is.True, result.ToJson());
            Assert.That(result.Boolean("executionSupported"), Is.True, result.ToJson());
            Assert.That(result.String("planHash"), Is.Not.Null.And.Not.Empty);
        }
        [Test] public void SpriteRecipeBindsOriginalPreviewReceiptForNoOpAndFrozenVerificationPaths()
        {
            var definition = FlowAuthoringServices.ParseValue(SpritePlan()).Property("caseDefinitions").Items.Single();
            var actions = definition.Property("normal").Property("children").Items;
            Assert.That(actions.Select(a => a.String("nodeId")), Is.EqualTo(new[] { "preview", "apply", "verify", "report" }));
            foreach (var node in actions.Where(a => a.String("nodeId") == "apply" || a.String("nodeId") == "verify"))
            {
                var binding = node.Property("bindings").Property("previewTaskId").Property("output");
                Assert.That(binding.String("nodeId"), Is.EqualTo("preview")); Assert.That(binding.String("path"), Is.EqualTo("/taskId"));
            }
            Assert.That(actions[2].Property("bindings").Property("paths").Property("output").String("path"), Is.EqualTo("/paths"));
            Assert.That(actions[2].Property("arguments").Boolean("recursive"), Is.False);
            Assert.That(definition.Property("finally").Property("children").Items, Is.Empty);
        }
        [Test] public void TextureRecipeHasOneApplyAndReadOnlyVerificationNoSecondReimport()
        {
            string plan = TexturePlan();
            Assert.That(plan.Split(new[] { "upilot.assetprobe.apply" }, StringSplitOptions.None).Length - 1, Is.EqualTo(1));
            Assert.That(plan, Does.Contain("upilot.assetprobe.verify_subassets")); Assert.That(plan, Does.Not.Contain("asset_reimport"));
            Assert.That(plan, Does.Contain("/paths"));
            var apply = FlowAuthoringServices.ParseValue(plan).Property("caseDefinitions").Items.Single().Property("normal").Property("children").Items[1];
            Assert.That(apply.Property("arguments").String("expectedOperationId"), Is.EqualTo("texture_importer"));
            Assert.That(apply.Property("bindings").Property("previewTaskId").Property("output").String("path"), Is.EqualTo("/taskId"));
            Assert.That(apply.Property("bindings").Property("previewParametersJson").Property("output").String("path"), Is.EqualTo("/parametersJson"));
        }
        [Test] public void UnknownRecipeIsRejectedBeforeAnyRun()
        { Assert.Throws<ArgumentException>(() => AssetProbeRecipes.BuildPlan("execute.arbitrary", "{}")); }
    }
}
