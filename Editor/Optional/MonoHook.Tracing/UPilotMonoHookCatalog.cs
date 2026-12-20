// -----------------------------------------------------------------------
// UPilot Editor - MonoHook point catalog backed by attribute discovery.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot
{
    public static class UPilotMonoHookCategoryId
    {
        public const string Lifecycle = "lifecycle";
        public const string GameObject = "gameObject";
        public const string Component = "component";
        public const string Transform = "transform";

    }

    [Serializable]
    public sealed class UPilotMonoHookPointDefinition
    {
        public string Id;
        public string DisplayName;
        public string CategoryId;
        public string CategoryDisplayName;
        public bool DefaultEnabled;
        public bool HighFrequency;
        public int Order;
        public int CategoryOrder;

        internal UPilotMonoHookPointDefinition(
            Type providerType,
            UPilotMonoHookPointAttribute attribute)
        {
            Id = string.IsNullOrWhiteSpace(attribute.Id)
                ? UPilotMonoHookPointIdentity.FromProviderType(providerType)
                : attribute.Id;
            DisplayName = attribute.DisplayName;
            CategoryId = attribute.Category;
            CategoryDisplayName = string.IsNullOrEmpty(attribute.CategoryDisplayName)
                ? attribute.Category
                : attribute.CategoryDisplayName;
            DefaultEnabled = attribute.DefaultEnabled;
            HighFrequency = attribute.HighFrequency;
            Order = attribute.Order;
            CategoryOrder = attribute.CategoryOrder;
        }
    }

    public static class UPilotMonoHookCatalog
    {
        public static IReadOnlyList<UPilotMonoHookPointDefinition> All =>
            UPilotMonoHookRegistry.Instance.Definitions;

        public static UPilotMonoHookPointDefinition Find(string id)
        {
            return UPilotMonoHookRegistry.Instance.Find(id)?.Definition;
        }

        public static void Refresh()
        {
            UPilotMonoHookRegistry.Instance.Refresh();
        }
    }
}
