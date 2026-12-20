// -----------------------------------------------------------------------
// UPilot optional URP Snapshot integration
// -----------------------------------------------------------------------

using System;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;
#if UNITY_6000_0_OR_NEWER
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.RenderGraphModule.Util;
#endif

namespace CodingRiver.UPilot
{
    /// <summary>
    /// Injects one temporary URP pass for a single Camera.Render call. The core
    /// Snapshot assembly discovers this provider by reflection, so Built-in
    /// projects do not require a URP assembly reference.
    /// </summary>
    public static class FastCaptureUrpDepthCapture
    {
        public static bool RenderDepthAndColor(
            Camera camera,
            RenderTexture rawDepth,
            RenderTexture linearDepth,
            Material depthMaterial)
        {
            if (camera == null || rawDepth == null || linearDepth == null || depthMaterial == null)
                return false;
            var additionalData = camera.GetComponent<UniversalAdditionalCameraData>();
            if (additionalData == null || additionalData.scriptableRenderer == null)
                return false;

            var pass = new SnapshotDepthPass(rawDepth, linearDepth, depthMaterial);
            Action<ScriptableRenderContext, Camera> enqueue = (context, renderingCamera) =>
            {
                if (renderingCamera == camera)
                {
                    CheckEffect();
                    additionalData.scriptableRenderer.EnqueuePass(pass);
                }
            };
            bool subscribed = false;
            Exception renderFailure = null;
            try
            {
                CheckEffect();
                RenderPipelineManager.beginCameraRendering += enqueue;
                subscribed = true;
                CheckEffect();
                camera.Render();
                return pass.Recorded;
            }
            catch (Exception error)
            {
                renderFailure = error;
                throw;
            }
            finally
            {
                // Always detach this managed callback, including after revocation, so a
                // later unrelated Camera render cannot invoke a stale Flow pass.
                if (subscribed) RenderPipelineManager.beginCameraRendering -= enqueue;
                ReleaseOwned(pass.Dispose, renderFailure);
            }
        }

        private static void CheckEffect() => FastCaptureNative.CheckEffect();

        private static void ReleaseOwned(Action release, Exception primaryFailure)
        {
            try
            {
                FastCaptureNative.ReleaseOwned(release);
            }
            catch (Exception error)
            {
                if (primaryFailure == null) throw;
                // Cleanup cannot replace the original render failure. A revoked release
                // remains explicitly failed; it never receives a new execution budget.
                PackageDiagnostics.LogException("FastCapture", error);
            }
        }

        private sealed class SnapshotDepthPass : ScriptableRenderPass, IDisposable
        {
            private static readonly int InputDepthId = Shader.PropertyToID("_UPilotDepthTexture");
            private readonly RenderTexture _rawDepth;
            private readonly RenderTexture _linearDepth;
            private readonly Material _material;
#if UNITY_6000_0_OR_NEWER
            private readonly RTHandle _rawHandle;
            private readonly RTHandle _linearHandle;
#endif

            public bool Recorded { get; private set; }

            public SnapshotDepthPass(
                RenderTexture rawDepth,
                RenderTexture linearDepth,
                Material material)
            {
                _rawDepth = rawDepth;
                _linearDepth = linearDepth;
                _material = material;
                renderPassEvent = RenderPassEvent.AfterRenderingTransparents;
                CheckEffect();
                ConfigureInput(ScriptableRenderPassInput.Depth);
#if UNITY_6000_0_OR_NEWER
                try
                {
                    CheckEffect();
                    _rawHandle = RTHandles.Alloc(rawDepth, "UPilot Snapshot Raw Depth");
                    CheckEffect();
                    _linearHandle = RTHandles.Alloc(linearDepth, "UPilot Snapshot Linear Depth");
                }
                catch (Exception error)
                {
                    ReleaseOwned(() => _rawHandle?.Release(), error);
                    throw;
                }
#endif
            }

#if !UNITY_6000_0_OR_NEWER
            public override void Execute(ScriptableRenderContext context, ref RenderingData renderingData)
            {
                var depth = renderingData.cameraData.renderer.cameraDepthTargetHandle;
                if (depth == null || depth.rt == null || depth.rt.depth == 0)
                    return;
                CheckEffect();
                var command = CommandBufferPool.Get("UPilot Snapshot Depth");
                Exception commandFailure = null;
                try
                {
                    // A one-shot Camera.Render can leave the copied global at a
                    // placeholder. Sample this camera's live depth attachment.
                    CheckEffect();
                    command.SetGlobalTexture(InputDepthId, depth.nameID, RenderTextureSubElement.Depth);
                    CheckEffect();
                    command.Blit(Texture2D.blackTexture, _rawDepth, _material, 0);
                    CheckEffect();
                    command.Blit(Texture2D.blackTexture, _linearDepth, _material, 1);
                    CheckEffect();
                    context.ExecuteCommandBuffer(command);
                    Recorded = true;
                }
                catch (Exception error)
                {
                    commandFailure = error;
                    throw;
                }
                finally
                {
                    ReleaseOwned(() => CommandBufferPool.Release(command), commandFailure);
                }
            }
#endif

#if UNITY_6000_0_OR_NEWER
            public override void RecordRenderGraph(RenderGraph renderGraph, ContextContainer frameData)
            {
                var resources = frameData.Get<UniversalResourceData>();
                // Sample the live camera depth attachment. The copied
                // cameraDepthTexture can still be at its clear value when a
                // one-shot Camera.Render pass is inserted at this event.
                var sourceDepth = resources.activeDepthTexture;
                if (!sourceDepth.IsValid()) return;

                var rawInfo = BuildInfo(_rawDepth);
                var linearInfo = BuildInfo(_linearDepth);
                CheckEffect();
                var raw = renderGraph.ImportTexture(_rawHandle, rawInfo);
                CheckEffect();
                var linear = renderGraph.ImportTexture(_linearHandle, linearInfo);
                var rawParameters = new RenderGraphUtils.BlitMaterialParameters(
                    sourceDepth,
                    raw,
                    _material,
                    2)
                {
                    sourceTexturePropertyID = InputDepthId,
                };
                var linearParameters = new RenderGraphUtils.BlitMaterialParameters(
                    sourceDepth,
                    linear,
                    _material,
                    3)
                {
                    sourceTexturePropertyID = InputDepthId,
                };
                CheckEffect();
                renderGraph.AddBlitPass(rawParameters, "UPilot Snapshot Raw Depth");
                CheckEffect();
                renderGraph.AddBlitPass(linearParameters, "UPilot Snapshot Linear Depth");
                Recorded = true;
            }

            private static RenderTargetInfo BuildInfo(RenderTexture texture) => new RenderTargetInfo
            {
                width = texture.width,
                height = texture.height,
                volumeDepth = texture.volumeDepth,
                msaaSamples = 1,
                format = texture.graphicsFormat,
                bindMS = texture.bindTextureMS,
            };
#endif

            public void Dispose()
            {
#if UNITY_6000_0_OR_NEWER
                ReleaseOwned(() => _rawHandle?.Release(), null);
                ReleaseOwned(() => _linearHandle?.Release(), null);
#endif
            }
        }
    }
}
