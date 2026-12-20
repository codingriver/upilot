// SPDX-License-Identifier: MIT
using System;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CodingRiver.UPilot.Rendering
{
    /// <summary>Public URP facts only. Getter paths never add camera components or use internal reflection.</summary>
    [InitializeOnLoad]
    public sealed class RenderingUrpProvider : IRenderingPipelineFactsProvider
    {
        [Serializable] private sealed class Facts
        {
            public string evidenceKind = "fact", pipelineAsset, cameraRenderType, renderTypeCoverage;
            public bool srpBatcherEnabled, dynamicBatchingEnabled, depthTexture, opaqueTexture, cameraAdditionalDataPresent;
            public int msaa;
            public float renderScale;
        }
        static RenderingUrpProvider() => RenderingFacts.PipelineProvider = new RenderingUrpProvider();
        public string Id => "urp-public-api";
        public string Version => "1";
        public bool Supports(RenderPipelineAsset pipeline) => pipeline is UniversalRenderPipelineAsset;
        public string[] Limitations => new[] { "URP 14–17 public asset/camera configuration only. Renderer features, active passes, shader SRP Batcher eligibility and actual draw calls remain unknown." };
        public string Read(Camera camera, Renderer renderer)
        {
            if (!(GraphicsSettings.currentRenderPipeline is UniversalRenderPipelineAsset asset)) return "";
            var data = camera == null ? null : camera.GetComponent<UniversalAdditionalCameraData>();
            return JsonUtility.ToJson(new Facts { pipelineAsset = RenderingFacts.Identity(asset).key, srpBatcherEnabled = asset.useSRPBatcher,
                dynamicBatchingEnabled = asset.supportsDynamicBatching, depthTexture = asset.supportsCameraDepthTexture, opaqueTexture = asset.supportsCameraOpaqueTexture,
                msaa = asset.msaaSampleCount, renderScale = asset.renderScale, cameraAdditionalDataPresent = data != null,
                cameraRenderType = data == null ? "unknown" : data.renderType.ToString(), renderTypeCoverage = data == null ? "additional camera data not present; no component was added" : "public configured camera type" });
        }
    }
}
