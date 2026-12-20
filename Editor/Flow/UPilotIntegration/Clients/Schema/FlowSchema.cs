using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class ActionDescriptor
    {
        public string Name;
        public string ActionType;
        public string Category;
        public string[] Parameters;
        public bool TargetRequired;
        public string DriverCapability;
        public int DefaultTimeoutMs;
        public bool HasSideEffects;
    }

    public static class ActionDescriptorFactory
    {
        public static ActionDescriptor Create(string actionName, Type actionType)
        {
            var category = GetCategory(actionName);
            return new ActionDescriptor
            {
                Name = actionName,
                ActionType = actionType?.FullName ?? string.Empty,
                Category = category,
                Parameters = new[] { "selector", "value", "expected", "timeout", "duration" },
                TargetRequired = RequiresTarget(actionName),
                DriverCapability = actionName.StartsWith("imgui_", StringComparison.Ordinal)
                    ? "imgui"
                    : category == "command" ? "editor" : "uitoolkit",
                DefaultTimeoutMs = UPilotFlowSchema.DefaultStepTimeoutMs,
                HasSideEffects = HasSideEffects(actionName),
            };
        }

        private static string GetCategory(string name)
        {
            if (name.StartsWith("imgui_", StringComparison.Ordinal)) return "imgui";
            if (name.StartsWith("assert_", StringComparison.Ordinal) || name.StartsWith("read_", StringComparison.Ordinal)) return "assertion";
            if (name.StartsWith("wait", StringComparison.Ordinal)) return "wait";
            if (name.Contains("menu") || name.Contains("popup")) return "menu";
            if (name.StartsWith("drag", StringComparison.Ordinal) || name is "scroll" or "hover" or "navigate_breadcrumb") return "navigation";
            if (name is "execute_command" or "validate_command") return "command";
            if (name == "screenshot") return "artifact";
            return "input";
        }

        private static bool RequiresTarget(string name)
        {
            return name is not ("wait" or "execute_command" or "validate_command" or "screenshot" or "menu_item");
        }

        private static bool HasSideEffects(string name)
        {
            return !name.StartsWith("assert_", StringComparison.Ordinal)
                   && !name.StartsWith("read_", StringComparison.Ordinal)
                   && !name.StartsWith("wait", StringComparison.Ordinal)
                   && name != "validate_command";
        }
    }

    [Serializable]
    public sealed class UPilotFlowSchemaDocument
    {
        public int schemaVersion = UPilotFlowSchema.CurrentVersion;
        public ActionDescriptor[] actions;
    }

    public static class UPilotFlowSchemaGenerator
    {
        public static string GenerateJson(IEnumerable<ActionDescriptor> descriptors)
        {
            var document = new UPilotFlowSchemaDocument
            {
                actions = descriptors.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray(),
            };
            return JsonUtility.ToJson(document, true);
        }
    }

}
