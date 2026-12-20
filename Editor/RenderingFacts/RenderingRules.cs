// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.Globalization;
using UnityEditor;

namespace CodingRiver.UPilot.Rendering
{
    public static class RenderingRules
    {
        public const string Version = "1";
        public static IEnumerable<RenderingFinding> Evaluate(RenderingRendererFact fact, string pipeline, bool supportsInstancing, string unityVersion = "", bool staticEnabled = false, bool dynamicEnabled = false, bool batchingKnown = true)
        {
            if (string.IsNullOrEmpty(fact.meshKey)) yield return Finding(fact, "mesh.not-applicable", "info", "fact", "Renderer has no shared MeshFilter/SkinnedMesh mesh; mesh-specific rules were not evaluated.");
            if (fact.materials.Any(x => x.missing)) yield return Finding(fact, "material.missing", "warning", "fact", "One or more shared material slots are empty.");
            if (fact.hasPropertyBlock) yield return Finding(fact, "batching.property-block", "info", "inference", "A property block exists; its full contents and batching compatibility remain unknown.");
            if (fact.materials.Any(x => x.disableBatching == "True")) yield return Finding(fact, "batching.shader-disabled", "info", "fact", "Shader DisableBatching=True is reported; this is not an actual draw-call measurement.");
            if (!supportsInstancing) yield return Finding(fact, "instancing.device-unsupported", "warning", "fact", "Current graphics device reports no instancing support.");
            else if (fact.materials.Any(x => !x.missing && !x.enableInstancing)) yield return Finding(fact, "instancing.material-disabled", "info", "fact", "At least one material has GPU instancing disabled; this is not a recommendation to enable it automatically.");
            if (fact.isPartOfStaticBatch) yield return Finding(fact, "static-batching.member", "info", "fact", "Renderer currently reports isPartOfStaticBatch; draw-call count was not measured.");
            if (!batchingKnown) yield return Finding(fact, "static-batching.configuration-unknown", "info", "inference", "Build-target batching configuration could not be read from a supported serialized layout.");
            else if (!staticEnabled) yield return Finding(fact, "static-batching.platform-disabled", "info", "fact", "Active build-target static batching is disabled.");
            else if ((fact.staticFlags & (int)StaticEditorFlags.BatchingStatic) == 0) yield return Finding(fact, "static-batching.flag-disabled", "info", "fact", "Object does not have BatchingStatic; no flags were changed.");
            else if (CommonCandidate(fact)) yield return Finding(fact, "static-batching.candidate", "info", "inference", "Configured static candidate. Vertex layout, shader/pass behavior, runtime memory and actual batch membership still require verification.");
            if (!batchingKnown) yield return Finding(fact, "dynamic-batching.configuration-unknown", "info", "inference", "Build-target batching configuration is unknown; no disabled or eligible claim is made.");
            else if (!dynamicEnabled) yield return Finding(fact, "dynamic-batching.platform-disabled", "info", "fact", "Active build-target dynamic batching is disabled. Pipeline configuration may impose additional constraints.");
            else if (HasDynamicThreshold(pipeline, unityVersion) && fact.meshVertexCount > 300) yield return Finding(fact, "dynamic-batching.vertex-limit", "info", "inference", "Known Built-in Unity 2022.3/6000.x dynamic mesh batching limit is at most 300 vertices; this mesh exceeds it. Shader attributes may impose a lower limit.");
            else yield return Finding(fact, "dynamic-batching.unknown", "info", "inference", "Shader-used vertex attributes, multi-pass behavior and pipeline-specific dynamic batching eligibility remain unknown; the candidate does not prove a draw-call reduction.");
            yield return Finding(fact, "visibility.geometric-only", "info", "inference", "Frustum intersection does not establish occlusion, LOD selection, shadow/pass participation, or actual rendering.");
            if (pipeline != "Built-in") yield return Finding(fact, "srp-batcher.unknown", "info", "inference", "SRP Batcher compatibility and actual batching require a verified shader/provider or capture; shared materials alone are insufficient.");
        }
        public static string InstancingCandidateKey(RenderingRendererFact fact)
        {
            if (!CommonCandidate(fact) || fact.hasPropertyBlock || fact.materials.Any(x => !x.enableInstancing) || fact.isPartOfStaticBatch) return "";
            // Only a conservative configuration candidate. Equality is never a claim of actual batching.
            return string.Join("|", new[] { fact.meshKey, string.Join(",", fact.materials.Select(x => x.identity.key)), fact.negativeScale.ToString(),
                fact.lightmapIndex.ToString(CultureInfo.InvariantCulture), fact.lightmapScaleOffset.ToString("R", CultureInfo.InvariantCulture), fact.realtimeLightmapIndex.ToString(CultureInfo.InvariantCulture), fact.realtimeLightmapScaleOffset.ToString("R", CultureInfo.InvariantCulture),
                fact.shadowCasting, fact.receiveShadows.ToString(), fact.lightProbeUsage, fact.reflectionProbeUsage,
                fact.sortingLayerId.ToString(), fact.sortingOrder.ToString(), fact.sortingGroupKey, fact.lodGroupKey });
        }
        public static bool HasDynamicThreshold(string pipeline, string unityVersion) => pipeline == "Built-in" && (unityVersion.StartsWith("2022.3.", StringComparison.Ordinal) || unityVersion.StartsWith("6000.", StringComparison.Ordinal));
        private static bool CommonCandidate(RenderingRendererFact fact) => fact.enabled && fact.active && fact.rendererType == "UnityEngine.MeshRenderer" && !string.IsNullOrEmpty(fact.meshKey) && fact.materials.Count > 0 && !fact.materials.Any(x => x.missing || x.disableBatching == "True");
        public static string SharedStateCandidateKey(RenderingRendererFact fact)
        {
            if (!CommonCandidate(fact) || fact.hasPropertyBlock) return "";
            return string.Join("|", fact.materials.Select(x => x.identity.key)) + "|" + fact.vertexAttributeCount + "|" + fact.negativeScale + "|" + fact.lightmapIndex + "|" + fact.realtimeLightmapIndex + "|" + fact.shadowCasting + "|" + fact.receiveShadows + "|" + fact.sortingLayerId + "|" + fact.sortingOrder + "|" + fact.sortingGroupKey + "|" + fact.lodGroupKey;
        }
        private static RenderingFinding Finding(RenderingRendererFact fact, string rule, string severity, string kind, string reason) => new() {
            id = fact.identity.key + "/" + rule, objectKey = fact.identity.key, ruleId = rule, severity = severity, evidenceKind = kind,
            reason = reason, observed = "", expected = "", coverage = kind == "fact" ? "complete" : "partial" };
    }
}
