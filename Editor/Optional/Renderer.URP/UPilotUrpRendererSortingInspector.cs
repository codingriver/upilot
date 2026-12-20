// SPDX-License-Identifier: MIT

using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace CodingRiver.UPilot
{
    // A matching pipeline registration is required: a generic CustomEditor loses to URP's own editors.
    [CustomEditor(typeof(MeshRenderer))]
    [SupportedOnRenderPipeline(typeof(UniversalRenderPipelineAsset))]
    [CanEditMultipleObjects]
    internal sealed class UPilotUrpMeshRendererSortingInspector : UPilotRendererSortingInspector
    {
        protected override string NativeEditorAssemblyName => UnityUrpEditorAssembly;
        protected override string NativeEditorTypeName => "UnityEditor.Rendering.Universal.Renderer2DMeshEditor";
    }

    [CustomEditor(typeof(SkinnedMeshRenderer))]
    [SupportedOnRenderPipeline(typeof(UniversalRenderPipelineAsset))]
    [CanEditMultipleObjects]
    internal sealed class UPilotUrpSkinnedMeshRendererSortingInspector : UPilotRendererSortingInspector
    {
        protected override string NativeEditorAssemblyName => UnityUrpEditorAssembly;
        protected override string NativeEditorTypeName => "UnityEditor.Rendering.Universal.SkinnedMeshEditor2DURP";
    }
}
