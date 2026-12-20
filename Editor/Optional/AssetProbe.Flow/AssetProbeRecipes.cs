// SPDX-License-Identifier: MIT
using System;
using Codingriver.AssetProbe.Editor;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.AssetProbe
{
    [Serializable] public sealed class AssetProbeRecipeInfo { public string id, version, label, parameterType, schema, description; }
    [Serializable] public sealed class AssetSpriteRecipeParameters
    {
        public string[] paths;
        public bool recursive = true;
        public SpriteAssetReference source, target;
    }

    /// <summary>Pure plan authoring and ordinary official Flow client calls. No second executor, queue or run restoration.</summary>
    public static class AssetProbeRecipes
    {
        public static AssetProbeRecipeInfo[] Catalog() => new[]
        {
            new AssetProbeRecipeInfo { id = "sprite_replace_verify_report", version = "1", label = "Sprite 替换 → 显式验证 → 报告", parameterType = typeof(AssetSpriteRecipeParameters).AssemblyQualifiedName,
                schema = AssetExecutionJson.Schema<AssetSpriteRecipeParameters>(), description = "One preview, one apply, supported-field readback, then a Flow artifact. No restoration after failure." },
            new AssetProbeRecipeInfo { id = "texture_import_verify_report", version = "1", label = "TextureImporter → 原重导入 → 子资源验证 → 报告", parameterType = typeof(TextureImporterParameters).AssemblyQualifiedName,
                schema = AssetExecutionJson.Schema<TextureImporterParameters>(), description = "Importer apply owns its one reimport. The following explicit verifier never reimports again." }
        };

        public static string BuildPlan(string recipeId, string parametersJson)
        {
            string previewStep, applyStep, verifyStep;
            FlowJsonValue arguments, verifyArguments;
            if (recipeId == "sprite_replace_verify_report")
            {
                var input = AssetExecutionJson.Read<AssetSpriteRecipeParameters>(parametersJson);
                if (input.paths == null || input.paths.Length == 0 || input.source == null || input.target == null) throw new ArgumentException("Explicit paths and Sprite identities are required.");
                arguments = FlowAuthoringServices.ParseValue(AssetExecutionJson.Write(input)); verifyArguments = arguments;
                previewStep = "upilot.assetprobe.sprite_preview"; applyStep = "upilot.assetprobe.sprite_apply"; verifyStep = "upilot.assetprobe.verify_sprite";
            }
            else if (recipeId == "texture_import_verify_report")
            {
                var input = AssetExecutionJson.Read<TextureImporterParameters>(parametersJson);
                if (input.paths == null || input.paths.Length == 0 || input.changes == null) throw new ArgumentException("Explicit importer paths and change mask are required.");
                if (input.platforms == null) input.platforms = Array.Empty<TexturePlatformChanges>();
                arguments = FlowAuthoringServices.ParseValue(AssetExecutionJson.Write(input));
                verifyArguments = FlowJsonValue.EmptyObject.With("paths", arguments.Property("paths")).With("recursive", arguments.Property("recursive"));
                previewStep = "upilot.assetprobe.texture_importer_preview"; applyStep = "upilot.assetprobe.apply"; verifyStep = "upilot.assetprobe.verify_subassets";
            }
            else throw new ArgumentException("Unknown registered AssetProbe recipe: " + recipeId);

            var preview = Action("preview", previewStep, arguments, 120000);
            var apply = Action("apply", applyStep, FlowJsonValue.EmptyObject.With("planId", FlowJsonValue.From("pending"))
                .With("token", FlowJsonValue.From("pending")), 600000).With("bindings", FlowJsonValue.EmptyObject
                    .With("planId", Output("preview", "/planId")).With("token", Output("preview", "/token")));
            var verify = Action("verify", verifyStep, verifyArguments.With("recursive", FlowJsonValue.From(false)), 120000)
                .With("bindings", FlowJsonValue.EmptyObject.With("paths", Output("preview", "/paths")));
            if (recipeId == "sprite_replace_verify_report")
            {
                apply = apply.With("bindings", apply.Property("bindings").With("previewTaskId", Output("preview", "/taskId")));
                verify = verify.With("bindings", verify.Property("bindings").With("previewTaskId", Output("preview", "/taskId")));
            }
            else
            {
                apply = apply.With("arguments", apply.Property("arguments").With("expectedOperationId", FlowJsonValue.From("texture_importer")))
                    .With("bindings", apply.Property("bindings").With("previewTaskId", Output("preview", "/taskId"))
                        .With("previewParametersJson", Output("preview", "/parametersJson")));
            }
            var report = Action("report", "upilot.assetprobe.report", FlowJsonValue.EmptyObject.With("operationSummary", FlowJsonValue.From("{}"))
                .With("verificationSummary", FlowJsonValue.From("{}")), 15000).With("bindings", FlowJsonValue.EmptyObject
                    .With("operationSummary", Output("apply", "/summaryJson")).With("verificationSummary", Output("verify", "/summaryJson")));
            var normal = FlowJsonValue.EmptyObject.With("kind", FlowJsonValue.From("Sequence")).With("nodeId", FlowJsonValue.From("normal"))
                .With("children", FlowJsonValue.ArrayValue(preview, apply, verify, report));
            var finallyNode = FlowJsonValue.EmptyObject.With("kind", FlowJsonValue.From("Sequence")).With("nodeId", FlowJsonValue.From("finally"))
                .With("children", FlowJsonValue.ArrayValue());
            var plan = FlowPlanBuilder.SingleCase(recipeId, normal.ToJson(), finallyNode.ToJson(), 960000,
                caseId: recipeId, selectionId: recipeId + "/current", finallyTimeoutMs: 10000, caseTimeoutMs: 930000);
            var authored = FlowAuthoringServices.ParseValue(plan.Json);
            // New native plans use the public suite spelling; selection remains only a legacy alias.
            return authored.With("suite", authored.Property("selection")).Without("selection").ToJson();
        }
        private static FlowJsonValue Action(string node, string step, FlowJsonValue arguments, long timeout) =>
            FlowAuthoringServices.ParseValue(FlowPlanBuilder.Action(node, step, arguments.ToJson(), timeout, 10000));
        private static FlowJsonValue Output(string node, string path) => FlowJsonValue.EmptyObject.With("output", FlowJsonValue.EmptyObject
            .With("nodeId", FlowJsonValue.From(node)).With("scope", FlowJsonValue.From("currentCase")).With("path", FlowJsonValue.From(path)));

        public static string Validate(string planJson) => FlowClient.ValidateFlowJson(planJson);
        public static string Admission(string planJson, string expectedPlanHash, string hashFormat) => FlowClient.AdmissionFlowJson(planJson, expectedPlanHash, hashFormat);
        public static string Start(string operationId, string planJson, string expectedPlanHash, string hashFormat) => FlowClient.StartFlowJson(operationId, planJson, expectedPlanHash, hashFormat);
        public static string Status(string runId, string operationId) => FlowClient.FlowStateJson(runId, operationId);
        public static string Cancel(string runId, string operationId) => FlowClient.CancelFlowJson(runId, operationId);
        public static string Artifacts(string runId, string operationId) => FlowClient.FlowArtifactsJson(runId, operationId);
    }
}
