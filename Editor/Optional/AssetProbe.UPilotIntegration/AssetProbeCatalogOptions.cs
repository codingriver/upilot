// SPDX-License-Identifier: MIT
// Static mirror of the public Python AssetProbe option contract; no runtime Python dependency.
using System;

namespace CodingRiver.UPilot.AssetProbe
{
    public static class AssetProbeCatalogOptions
    {
        public static string[] Allowed(string mode)
        {
            switch (mode)
            {
                case "DependencyManifest": return new[] { "rootAssets" };
                case "CleanupCandidates": return new[] { "keepPaths", "reviewPaths" };
                case "ComponentUsage": return new[] { "componentType", "includeDisabled", "includeInactive" };
                case "DependencyHierarchy": return new[] { "filterCode", "filterScripts", "includePackages", "maxDepth", "strategy" };
                case "DirectDependency": return new[] { "filterCode", "filterScripts", "includePackages", "strategy" };
                case "DirectReverseDependency": return new[] { "includeLoadedScenes", "includePackages", "strategy" };
                case "HierarchyConvention": return new[] { "allowedLayers", "allowedTags", "checkDefaultNames", "checkDuplicateSiblings", "checkUnnamedLayer", "checkWhitespace", "defaultNames", "includeInactive", "nameRegex" };
                case "MissingReference": return new[] { "includeInactive" };
                case "MissingScript": return new[] { "includeInactive" };
                case "MissingSprite": return new[] { "checkCustomSprite", "checkImage", "checkSpriteRenderer", "includeInactive" };
                case "PrefabColliderStatistics": return new[] { "includeInactive" };
                case "PrefabDependencyHealth": return new[] { "highFanIn", "highFanOut", "reportIsolated", "reportLeaves", "reportRoots" };
                case "PrefabNested": return Array.Empty<string>();
                case "PrefabOverride": return new[] { "includeAddedComponents", "includeAddedObjects", "includeAnimator", "includePropertyOverrides", "includeRemovedComponents" };
                case "PrefabReference": return Array.Empty<string>();
                case "PrefabVariant": return Array.Empty<string>();
                case "RecursiveDependency": return new[] { "filterCode", "filterScripts", "includePackages", "maxDepth", "strategy" };
                case "RecursiveReverseDependency": return new[] { "includeLoadedScenes", "includePackages", "maxDepth", "strategy" };
                case "ReverseDependencyHierarchy": return new[] { "includeLoadedScenes", "includePackages", "maxDepth", "strategy" };
                case "SceneObjectReference": return new[] { "includeInactive" };
                case "SceneObjectStatistics": return new[] { "includeInactive" };
                case "SpriteExactReference": return new[] { "includeLoadedScenes", "includePackages" };
                case "UITextLocalization": return new[] { "checkDisabled", "checkDuplicate", "checkEmpty", "checkHardcoded", "ignoreNumericOnly", "includeInactive", "includeTmp", "localizationComponents", "localizationKeyRegex", "maxLength" };
                default: throw new ArgumentException("Unsupported AssetProbe audit mode.", nameof(mode));
            }
        }
    }
}
