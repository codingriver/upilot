using System;
using System.Linq;
using System.Xml.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Native source spelling only; execution and persisted plans retain Selection.</summary>
    public static class FlowSuiteSource
    {
        public static XElement Read(XElement root, out string field, bool required = false) =>
            Read(root, out field, out _, required);

        // Return the actual row array and its authored coordinate, not the enclosing object.
        public static XElement Read(XElement root, out string field, out string group, bool required = false)
        {
            var suite = Property(root, "suite");
            var legacy = Property(root, "selection");
            field = suite != null || legacy == null ? "suite" : "selection";
            group = "";
            if (suite != null && legacy != null)
                throw new FlowArgumentValidationException("FLOW_SUITE_ALIAS_CONFLICT", "suite",
                    "suite 与 selection 不能同时声明；请选择其中一种执行项写法。");
            var rows = suite ?? legacy;
            if ((string)suite?.Attribute("type") == "object")
            {
                foreach (var member in suite.Elements())
                    if (Name(member) != "group" && Name(member) != "items" && Name(member) != "skipIntermediateFinally")
                        throw new FlowArgumentValidationException("FLOW_UNKNOWN_FIELD", "suite." + Name(member), "Unknown suite field.");
                ReadSkipIntermediateFinally(root);
                var label = Property(suite, "group");
                if (label != null)
                {
                    if ((string)label.Attribute("type") != "string") throw InvalidGroup();
                    group = label.Value.Trim();
                    for (int i = 0; i < group.Length; i++)
                    {
                        if (char.IsSurrogate(group[i]) && !char.IsSurrogatePair(group, i)) throw InvalidGroup();
                        int c = char.ConvertToUtf32(group, i);
                        if (c > 0xFFFF) i++;
                        // Basic Latin letters plus CJK unified/compatibility ideographs.
                        if (c == ' ' || c >= 'a' && c <= 'z' || c >= 'A' && c <= 'Z' || c == 0x3007
                            || c >= 0x3400 && c <= 0x4DBF || c >= 0x4E00 && c <= 0x9FFF
                            || c >= 0xF900 && c <= 0xFAD9 || c >= 0x20000 && c <= 0x2EE5D
                            || c >= 0x2F800 && c <= 0x2FA1D || c >= 0x30000 && c <= 0x323AF) continue;
                        throw InvalidGroup();
                    }
                }
                field = "suite.items";
                rows = Property(suite, "items");
                if ((string)rows?.Attribute("type") != "array")
                    throw new FlowArgumentValidationException("FLOW_ARRAY_REQUIRED", field, "套件的 items 必须为数组。");
            }
            if (!required) return rows;
            if (rows == null)
                throw new FlowArgumentValidationException("FLOW_SUITE_REQUIRED", field, "缺少 suite 执行项数组（兼容旧 selection）。");
            if ((string)rows.Attribute("type") != "array")
                throw new FlowArgumentValidationException("FLOW_ARRAY_REQUIRED", field, "执行项必须为数组。");
            if (!rows.Elements().Any())
                throw new FlowArgumentValidationException("FLOW_SELECTION_EMPTY", field, "执行项数组不能为空。");
            return rows;
        }

        public static bool ReadSkipIntermediateFinally(XElement root)
        {
            var value = Property(Property(root, "suite"), "skipIntermediateFinally");
            if (value == null) return false;
            if ((string)value.Attribute("type") != "boolean")
                throw new FlowArgumentValidationException("FLOW_SUITE_POLICY_INVALID", "suite.skipIntermediateFinally", "Expected a boolean.");
            return value.Value == "true";
        }

        public const int RegressionTier = 1000, SmokeTier = 2000;

        // Discovery metadata only. Never copy into the canonical plan or influence row order.
        public static int ReadTier(XElement row, string path)
        {
            var value = Property(row, "tier");
            if (value == null) return 0;
            if ((string)value.Attribute("type") == "number" && int.TryParse(value.Value,
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int tier)) return tier;
            throw new FlowArgumentValidationException("FLOW_SELECTION_TIER_INVALID", path + ".tier", "执行项 tier 必须为非负 32 位整数。");
        }

        public static string TierLabel(int tier) => tier >= SmokeTier ? "冒烟" : tier >= RegressionTier ? "回归" : tier > 0 ? "仅全量" : "未定级";

        private static string Name(XElement item) => (string)item.Attribute("item") ?? item.Name.LocalName;
        private static XElement Property(XElement item, string name) => item?.Elements().FirstOrDefault(child => Name(child) == name);
        private static FlowArgumentValidationException InvalidGroup() => new("FLOW_SUITE_GROUP_INVALID", "suite.group",
            "套件分组必须为字符串，只允许中文汉字、英文字母及空格。");

        public static string CanonicalRowPath(string path, string authoredArray) =>
            path.StartsWith(authoredArray + "[", StringComparison.Ordinal) ? "selection" + path.Substring(authoredArray.Length) : path;
    }
}
