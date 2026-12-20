using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    internal sealed class FlowCapabilityArguments
    {
        internal FlowObjectSelector target;
        internal string scenePath, sceneGuid, sceneHandle, assetPath, assetGuid, localFileId;
        internal string condition, componentType, propertyPath, op, action, restoreKey, sourceInstanceId;
        internal int componentIndex = -1;
        internal double tolerance;
        internal FlowValue value;
        internal bool IsRestore => action == "restore";

        // Waits share the corresponding assertion grammar, not its completion policy.
        internal static string ObservationKind(string kind) => kind == "component_wait" ? "component_assert"
            : kind == "asset_wait" ? "asset_assert" : kind;

        internal static string[] Fields(string kind)
        {
            kind = ObservationKind(kind);
            if (kind == "object_set_active") return new[] { "target", "action", "restoreKey", "value" };
            if (kind == "component_set") return new[] { "target", "action", "restoreKey", "componentType", "componentIndex", "propertyPath", "valueType", "value" };
            var common = new[] { "condition", "op", "expected", "tolerance" };
            if (kind == "scene_assert") return common.Concat(new[] { "scenePath", "sceneGuid", "sceneHandle" }).ToArray();
            if (kind == "asset_assert") return common.Concat(new[] { "assetPath", "assetGuid", "localFileId", "propertyPath", "valueType" }).ToArray();
            if (kind == "component_assert") return common.Concat(new[] { "target", "sourceInstanceId", "componentType", "componentIndex", "propertyPath", "valueType" }).ToArray();
            if (kind == "object_assert") return common.Concat(new[] { "target", "sourceInstanceId" }).ToArray();
            return common.Concat(new[] { "target" }).ToArray();
        }

        internal static FlowCapabilityArguments Parse(string json, string kind)
        {
            kind = ObservationKind(kind);
            var root = FlowCapabilityJson.Object(json, Fields(kind));
            var a = new FlowCapabilityArguments();
            bool setter = kind == "object_set_active" || kind == "component_set";
            a.action = setter ? FlowCapabilityJson.String(root, "action", "set") : "assert";
            if (setter)
            {
                if (a.action != "set" && a.action != "restore") throw new FormatException("action must be set or restore.");
                a.restoreKey = FlowCapabilityJson.String(root, "restoreKey", required: true);
                if (!Regex.IsMatch(a.restoreKey, @"\A[A-Za-z0-9_.-]{1,100}\z")) throw new FormatException("Invalid restoreKey.");
                if (a.IsRestore)
                {
                    FlowCapabilityJson.Fields(root, "action", "restoreKey"); return a;
                }
            }
            if (kind == "scene_assert")
            {
                a.scenePath = FlowCapabilityJson.String(root, "scenePath");
                a.sceneGuid = FlowCapabilityJson.String(root, "sceneGuid");
                a.sceneHandle = FlowCapabilityJson.String(root, "sceneHandle");
                FlowTargetService.ValidateScene(a.scenePath, a.sceneGuid, a.sceneHandle);
            }
            else if (kind == "asset_assert")
            {
                a.assetPath = FlowCapabilityJson.String(root, "assetPath");
                a.assetGuid = FlowCapabilityJson.String(root, "assetGuid");
                a.localFileId = FlowCapabilityJson.String(root, "localFileId");
                FlowPropertyService.ValidateAssetSelector(a.assetPath, a.assetGuid, a.localFileId);
            }
            else
            {
                if (kind == "object_assert" || kind == "component_assert")
                {
                    a.sourceInstanceId = FlowCapabilityJson.String(root, "sourceInstanceId");
                    if (root.Element("sourceInstanceId") != null && string.IsNullOrWhiteSpace(a.sourceInstanceId))
                        throw new FormatException("sourceInstanceId must be nonempty.");
                    if ((root.Element("target") != null) == !string.IsNullOrEmpty(a.sourceInstanceId))
                        throw new FormatException("Specify exactly one target or sourceInstanceId.");
                }
                if (string.IsNullOrEmpty(a.sourceInstanceId)) a.target = FlowTargetJson.Selector(root.Element("target"));
                else if (root.Element("componentType") != null || root.Element("componentIndex") != null)
                    throw new FormatException("A component creation source supplies its exact type and identity.");
            }
            if (kind.StartsWith("component_", StringComparison.Ordinal) && string.IsNullOrEmpty(a.sourceInstanceId))
            {
                a.componentType = FlowCapabilityJson.String(root, "componentType", required: true);
                if (!a.componentType.Contains(".")) throw new FormatException("componentType requires its fully qualified name.");
                a.componentIndex = FlowCapabilityJson.Integer(root, "componentIndex");
                if (root.Element("componentIndex") != null && a.componentIndex < 0) throw new FormatException("componentIndex must be nonnegative when supplied.");
            }
            a.condition = setter ? kind == "component_set" ? "property" : "activeSelf"
                : FlowCapabilityJson.String(root, "condition", "exists");
            string valueType;
            if (a.condition == "property" && (kind == "component_assert" || kind == "component_set" || kind == "asset_assert"))
            {
                a.propertyPath = FlowCapabilityJson.String(root, "propertyPath", required: true);
                FlowPropertyService.ValidatePath(a.propertyPath);
                valueType = FlowCapabilityJson.String(root, "valueType", required: true);
            }
            else
            {
                if (root.Element("propertyPath") != null || root.Element("valueType") != null)
                    throw new FormatException("propertyPath/valueType require the property condition.");
                valueType = ConditionType(kind, a.condition);
            }
            string valueKey = setter ? "value" : "expected";
            var node = root.Element(valueKey);
            a.value = node == null && !setter && valueType == "boolean" ? FlowValue.Boolean(true)
                : FlowValue.FromJson(valueType, FlowCapabilityJson.Json(node));
            a.op = setter ? "eq" : FlowCapabilityJson.String(root, "op", "eq");
            if (a.op == "approx" && root.Element("tolerance") == null)
                throw new FormatException("approx requires an explicit tolerance.");
            a.tolerance = FlowCapabilityJson.Number(root, "tolerance");
            FlowValueComparer.ValidateComparison(a.value, a.op, a.tolerance);
            return a;
        }

        private static string ConditionType(string kind, string condition)
        {
            string[] booleans = kind == "scene_assert" ? new[] { "exists", "loaded", "active", "dirty" }
                : kind == "asset_assert" ? new[] { "exists" }
                : kind == "component_assert" ? new[] { "exists", "enabled" }
                : new[] { "exists", "activeSelf", "activeInHierarchy" };
            if (booleans.Contains(condition)) return "boolean";
            if (kind == "scene_assert" && condition == "rootCount" || kind.StartsWith("object_", StringComparison.Ordinal) && condition == "layer") return "integer";
            if (kind == "asset_assert" && (condition == "type" || condition == "guid")
                || kind.StartsWith("object_", StringComparison.Ordinal) && (condition == "name" || condition == "tag")) return "string";
            throw new FormatException("Unsupported condition for " + kind + ": " + condition);
        }
    }
}
