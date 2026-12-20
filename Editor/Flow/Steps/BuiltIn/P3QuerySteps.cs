using System;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    internal sealed class P3QueryArguments
    {
        internal string assetPath, condition, propertyName, dependencyPath, op;
        internal bool recursive;
        internal FlowValue expected;

        internal static P3QueryArguments Parse(string json, string kind)
        {
            bool material = kind == "material";
            bool dependencies = kind == "dependencies";
            var root = FlowCapabilityJson.Object(json, dependencies
                ? new[] { "assetPath", "dependencyPath", "recursive", "expected" }
                : material ? new[] { "materialPath", "condition", "propertyName", "expected", "operator" }
                : new[] { "assetPath", "condition", "expected", "operator" });
            var a = new P3QueryArguments
            {
                assetPath = FlowCapabilityJson.String(root, material ? "materialPath" : "assetPath", required: true),
                op = dependencies ? "eq" : FlowCapabilityJson.String(root, "operator", "eq"),
            };
            ValidatePath(a.assetPath);
            string type;
            if (dependencies)
            {
                if (!a.assetPath.StartsWith("Assets/", StringComparison.Ordinal))
                    throw new FormatException("The shared file dependency query requires an Assets/ source path.");
                a.condition = "containsDependency";
                a.dependencyPath = FlowCapabilityJson.String(root, "dependencyPath", required: true);
                ValidatePath(a.dependencyPath);
                a.recursive = FlowCapabilityJson.Boolean(root, "recursive");
                type = "boolean";
            }
            else
            {
                a.condition = FlowCapabilityJson.String(root, "condition", required: true);
                if (material)
                {
                    if (a.condition != "shaderName" && a.condition != "propertyExists" && a.condition != "propertyType")
                        throw new FormatException("Unsupported material condition.");
                    if (a.condition == "shaderName")
                    {
                        if (root.Element("propertyName") != null) throw new FormatException("propertyName requires a property condition.");
                    }
                    else a.propertyName = FlowCapabilityJson.String(root, "propertyName", required: true);
                    type = a.condition == "propertyExists" ? "boolean" : "string";
                }
                else
                {
                    if (!new[] { "imported", "supported", "propertyCount", "errorCount", "warningCount" }.Contains(a.condition))
                        throw new FormatException("Unsupported shader condition.");
                    type = a.condition == "imported" || a.condition == "supported" ? "boolean" : "integer";
                }
            }
            a.expected = FlowValue.FromJson(type, FlowCapabilityJson.Json(root.Element("expected")));
            FlowValueComparer.ValidateComparison(a.expected, a.op, 0);
            return a;
        }

        private static void ValidatePath(string path)
        {
            if (!(path.StartsWith("Assets/", StringComparison.Ordinal) || path.StartsWith("Packages/", StringComparison.Ordinal))
                || path.IndexOf('\\') >= 0 || path.EndsWith(".meta", StringComparison.OrdinalIgnoreCase)
                || path.Split('/').Any(p => p.Length == 0 || p == "." || p == ".." || p != p.Trim()
                    || p.EndsWith(".", StringComparison.Ordinal) || p.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || p.Any(char.IsControl)))
                throw new FormatException("An exact canonical Assets/ or Packages/ asset path is required.");
        }
    }

    [Serializable]
    internal sealed class P3QueryCheckpoint
    {
        public string arguments, assetPath, assetGuid, condition, propertyName, dependencyPath, comparisonOperator, reason, receiptJson;
        public long observedAt;
        public FlowValue actual, expected;
        public bool matched;
    }

    /// <summary>Three bounded synchronous queries; Poll returns the cached result and never queries again.</summary>
    public abstract class P3QueryStep : FlowReadOnlyStepBase, IFlowStepMetadataProvider
    {
        protected abstract string Kind { get; }

        public override string Validate(string runId, string instanceId, string contextJson, string arguments)
        {
            try { P3QueryArguments.Parse(arguments, Kind); return ValidationOk(); }
            catch (Exception ex) when (ex is FormatException || ex is ArgumentException)
            { return ValidationError("STEP_QUERY_ARGUMENT_INVALID", ex.Message); }
        }

        public override void Execute(string runId, string instanceId, string contextJson, string arguments)
        {
            var a = P3QueryArguments.Parse(arguments, Kind);
            string admission = FlowStepServices.Current.CheckCurrentStepAdmission(DescribeMetadata());
            if (!string.IsNullOrEmpty(admission)) throw new FlowStepException(admission, "A stable authoritative EditMode observation is required.");
            var evidence = new P3QueryCheckpoint
            {
                arguments = arguments, assetPath = a.assetPath, condition = a.condition,
                propertyName = a.propertyName, dependencyPath = a.dependencyPath,
                comparisonOperator = a.op, expected = a.expected,
            };
            try
            {
                if (AssetDatabase.LoadMainAssetAtPath(a.assetPath) == null || AssetDatabase.IsValidFolder(a.assetPath))
                    throw new InvalidOperationException("The source must be an existing imported asset file.");
                evidence.assetGuid = AssetDatabase.AssetPathToGUID(a.assetPath, AssetPathToGUIDOptions.OnlyExistingAssets);
                if (string.IsNullOrEmpty(evidence.assetGuid)) throw new InvalidOperationException("Source asset identity is unavailable.");
                if (Kind == "material")
                {
                    var actual = UPilotMaterialService.ReadMaterial(a.assetPath);
                    evidence.receiptJson = JsonUtility.ToJson(actual);
                    if (!actual.shaderAvailable)
                        throw new InvalidOperationException("The material shader is unavailable; property absence was not confirmed.");
                    var property = actual.properties.SingleOrDefault(p => p.name == a.propertyName);
                    if (a.condition == "propertyType" && property == null)
                        throw new InvalidOperationException("The requested shader property does not exist.");
                    evidence.actual = a.condition == "shaderName" ? FlowValue.String(actual.shaderName)
                        : a.condition == "propertyExists" ? FlowValue.Boolean(property != null)
                        : FlowValue.String(property.type);
                }
                else if (Kind == "shader")
                {
                    var actual = UPilotMaterialService.InspectShader(new ShaderInspectPayload { assetPath = a.assetPath, includeWarnings = true });
                    evidence.receiptJson = JsonUtility.ToJson(actual);
                    if ((a.condition == "errorCount" || a.condition == "warningCount")
                        && (!actual.messagesAvailable || !actual.messagesReadComplete))
                        throw new FlowStepException("STEP_SHADER_MESSAGES_UNAVAILABLE", "Shader message enumeration was not completely observed.");
                    evidence.actual = a.condition == "imported" ? FlowValue.Boolean(actual.imported)
                        : a.condition == "supported" ? FlowValue.Boolean(actual.supported)
                        : FlowValue.Integer(a.condition == "propertyCount" ? actual.propertyCount
                            : a.condition == "errorCount" ? actual.errorCount : actual.warningCount);
                }
                else
                {
                    var actual = UPilotAssetService.ReadFileDependencies(a.assetPath, a.recursive);
                    evidence.receiptJson = JsonUtility.ToJson(actual);
                    if (!actual.coverageComplete || actual.truncated || actual.partial || !actual.cleanupVerified)
                        throw new InvalidOperationException("The file dependency query is incomplete.");
                    evidence.actual = FlowValue.Boolean(actual.dependencies.Any(d => d.assetPath == a.dependencyPath));
                }
                evidence.observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                evidence.matched = FlowValueComparer.Matches(evidence.actual, evidence.expected, a.op);
                evidence.reason = evidence.matched ? "matched" : "conditionMismatch";
                string checkpoint = JsonUtility.ToJson(evidence);
                SaveCheckpoint(runId, instanceId, checkpoint);
                if (evidence.matched) Succeed();
                else Fail("STEP_QUERY_ASSERT_FAILED", "The observed " + a.condition + " did not match.", checkpoint);
            }
            catch (Exception ex)
            {
                evidence.observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                evidence.reason = "observationFailed";
                SaveCheckpoint(runId, instanceId, JsonUtility.ToJson(evidence));
                if (ex is FlowStepException) throw;
                throw new FlowStepException("STEP_QUERY_OBSERVATION_FAILED", "The query failed; absence or a zero count was not inferred.", ex);
            }
        }

        public FlowStepMetadata DescribeMetadata()
        {
            bool material = Kind == "material", dependencies = Kind == "dependencies";
            string pathKey = material ? "materialPath" : "assetPath";
            string properties = "\"" + pathKey + "\":{\"type\":\"string\"},\"expected\":{}";
            string required = "\"" + pathKey + "\",\"expected\"";
            if (dependencies)
            {
                properties += ",\"dependencyPath\":{\"type\":\"string\"},\"recursive\":{\"type\":\"boolean\"}";
                required += ",\"dependencyPath\"";
            }
            else
            {
                properties += ",\"condition\":{\"type\":\"string\",\"enum\":"
                    + (material ? "[\"shaderName\",\"propertyExists\",\"propertyType\"]" : "[\"imported\",\"supported\",\"propertyCount\",\"errorCount\",\"warningCount\"]")
                    + "},\"operator\":{\"type\":\"string\",\"enum\":[\"eq\",\"contains\",\"gt\",\"gte\",\"lt\",\"lte\"]}";
                if (material) properties += ",\"propertyName\":{\"type\":\"string\"}";
                required += ",\"condition\"";
            }
            return new FlowStepMetadata
            {
                argumentSchema = "{\"type\":\"object\",\"properties\":{" + properties + "},\"required\":[" + required + "],\"additionalProperties\":false}",
                allowedModes = new[] { "edit" }, requirements = new[] { "authoritativeEditor" },
                resourceClaims = Array.Empty<string>(), completionKind = "observedResult", recoverySupport = "unsupported",
                inputSchema = "{\"type\":\"object\",\"additionalProperties\":false}", outputSchema = "{\"type\":\"object\",\"additionalProperties\":false}",
            };
        }
    }

    [FlowStep("upilot.material_assert", Subtitle = "验证材质属性", Description = "通过共享查询验证材质的着色器名称或属性元数据。")]
    public sealed class MaterialAssertStep : P3QueryStep { protected override string Kind => "material"; }
    [FlowStep("upilot.shader_assert", Subtitle = "验证着色器状态", Description = "验证已导入着色器的诊断信息，不触发编译或导入。")]
    public sealed class ShaderAssertStep : P3QueryStep { protected override string Kind => "shader"; }
    [FlowStep("upilot.asset_dependencies_assert", Subtitle = "验证资源依赖", Description = "验证精确的正向文件依赖，不遍历对象引用图。")]
    public sealed class AssetDependenciesAssertStep : P3QueryStep { protected override string Kind => "dependencies"; }
}
