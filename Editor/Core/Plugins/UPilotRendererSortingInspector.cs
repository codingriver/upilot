// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.ExceptionServices;
using UnityEditor;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot
{
    /// <summary>
    /// Adds sorting controls after an explicitly selected official renderer inspector.
    /// The registered CustomEditor remains a native-editor proxy while the plugin is off.
    /// </summary>
    internal abstract class UPilotRendererSortingInspector : UnityEditor.Editor
    {
        internal const string UrpAdapterAssembly = "UPilot.Renderer.URP.Editor";
        internal const string UnityUrpEditorAssembly = "Unity.RenderPipelines.Universal.2D.Editor.Overrides";
        private const string UrpAssetType = "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset";
        private static readonly HashSet<UPilotRendererSortingInspector> Instances = new HashSet<UPilotRendererSortingInspector>();
        private static readonly PropertyInfo NativeTargetIndex = typeof(UnityEditor.Editor).GetProperty(
            "referenceTargetIndex", BindingFlags.Instance | BindingFlags.NonPublic);

        private UnityEditor.Editor nativeEditor;
        private MethodInfo nativeSceneGui;
        private MethodInfo nativeSceneGuiEnabled;
        private Object[] ownedTargets;
        private string diagnosticScope;
        private bool sortingDrawFailed;

        protected abstract string NativeEditorTypeName { get; }
        protected virtual string NativeEditorAssemblyName => typeof(UnityEditor.Editor).Assembly.GetName().Name;

        internal UnityEditor.Editor NativeEditor => nativeEditor;

        protected virtual void OnEnable()
        {
            diagnosticScope = "renderer-sorting|" + UPilotEntityIds.ToWireId(this);
            ownedTargets = targets;
            Instances.Add(this);
            var nativeType = FindLoadedType(NativeEditorAssemblyName, NativeEditorTypeName);
            if (nativeType == null || !typeof(UnityEditor.Editor).IsAssignableFrom(nativeType) ||
                typeof(UPilotRendererSortingInspector).IsAssignableFrom(nativeType))
            {
                Logger.LogError("RendererSorting", "[UPilot] Cannot create the official renderer Inspector: " + NativeEditorTypeName + ".");
                return;
            }

            // Supplying an explicit type is essential: default CreateEditor would select this proxy again.
            nativeEditor = CreateEditor(ownedTargets, nativeType);
            if (nativeEditor == null)
            {
                Logger.LogError("RendererSorting", "[UPilot] Creating the official renderer Inspector returned null: " + NativeEditorTypeName + ".");
                return;
            }
            nativeSceneGui = FindSceneGui(nativeType);
            nativeSceneGuiEnabled = FindSceneGuiEnabled(nativeType);
        }

        protected virtual void OnDisable()
        {
            Instances.Remove(this);
            nativeSceneGui = null;
            nativeSceneGuiEnabled = null;
            ownedTargets = null;
            if (nativeEditor != null)
            {
                DestroyImmediate(nativeEditor);
                nativeEditor = null;
            }
            if (sortingDrawFailed && diagnosticScope != null)
                Logger.CloseDiagnostics(diagnosticScope);
        }

        public override void OnInspectorGUI()
        {
            if (nativeEditor == null)
            {
                EditorGUILayout.HelpBox("UPilot 无法加载当前 Renderer 的官方 Inspector，请检查 Console。", MessageType.Error);
                return;
            }

            nativeEditor.ResetTarget();
            nativeEditor.OnInspectorGUI();
            // The off path never discovers, updates or applies the additional serialized sorting fields.
            if (UPilotEditorPluginManager.RendererSortingActive)
            {
                try
                {
                    DrawSortingFields();
                    if (sortingDrawFailed)
                    {
                        Logger.CloseDiagnostics(diagnosticScope);
                        sortingDrawFailed = false;
                    }
                }
                catch (ExitGUIException)
                {
                    // ExitGUI is normal IMGUI control flow, not a plugin failure.
                    throw;
                }
                catch (Exception exception)
                {
                    sortingDrawFailed = true;
                    Logger.ReportFailure("RendererSorting", "绘制 Renderer 排序字段失败；原生 Inspector 已正常绘制。",
                        exception, diagnosticScope);
                }
            }
        }

        protected void OnSceneGUI()
        {
            if (nativeSceneGui == null)
                return;
            try
            {
                // MeshRenderer's native guard controls which SceneView may draw its LOD label.
                // Keep the guard local to the matching native editor so Skinned Bounds stay enabled.
                if (nativeSceneGuiEnabled != null && !(bool)nativeSceneGuiEnabled.Invoke(null, null))
                    return;
            }
            catch (TargetInvocationException exception) when (exception.InnerException != null)
            {
                ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            }
            WithNativeTarget(editor =>
            {
                try
                {
                    nativeSceneGui.Invoke(editor, null);
                }
                catch (TargetInvocationException exception) when (exception.InnerException != null)
                {
                    ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                }
            });
        }

        // Unity calls SceneGUI once per selected target. Its target index belongs to the outer Editor;
        // synchronize the owned inner Editor rather than repeatedly drawing the first target's bounds.
        internal void WithNativeTarget(Action<UnityEditor.Editor> action)
        {
            if (nativeEditor == null || action == null)
                return;
            var index = Array.IndexOf(ownedTargets, target);
            if (index < 0)
                return;
            if (NativeTargetIndex == null || !NativeTargetIndex.CanWrite)
                throw new InvalidOperationException("Unity's renderer Editor target cursor is unavailable.");
            try
            {
                // MoveNextTarget reads Editor.targets, which Unity forbids during multi-object SceneGUI.
                // Change only this owned Editor's cursor, never Unity's CustomEditor registrations.
                NativeTargetIndex.SetValue(nativeEditor, index, null);
                action(nativeEditor);
            }
            finally
            {
                nativeEditor.ResetTarget();
            }
        }

        public override bool RequiresConstantRepaint() => nativeEditor != null && nativeEditor.RequiresConstantRepaint();
        public override bool UseDefaultMargins() => nativeEditor == null || nativeEditor.UseDefaultMargins();
        public override bool HasPreviewGUI() => nativeEditor != null && nativeEditor.HasPreviewGUI();
        public override GUIContent GetPreviewTitle() => nativeEditor != null ? nativeEditor.GetPreviewTitle() : base.GetPreviewTitle();
        public override void DrawPreview(Rect previewArea)
        {
            if (nativeEditor != null)
                nativeEditor.DrawPreview(previewArea);
        }
        public override void OnPreviewGUI(Rect rect, GUIStyle background) => WithNativeTarget(editor => editor.OnPreviewGUI(rect, background));
        public override void OnInteractivePreviewGUI(Rect rect, GUIStyle background) => WithNativeTarget(editor => editor.OnInteractivePreviewGUI(rect, background));
        public override void OnPreviewSettings()
        {
            if (nativeEditor != null)
                nativeEditor.OnPreviewSettings();
        }

        private void DrawSortingFields()
        {
            serializedObject.Update();
            var layer = serializedObject.FindProperty("m_SortingLayerID");
            var order = serializedObject.FindProperty("m_SortingOrder");
            if (layer == null || order == null)
                throw new InvalidOperationException("The selected Renderer does not expose serialized sorting fields.");

            int? changedLayer = null;
            int? changedOrder = null;
            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
            {
                EditorGUILayout.LabelField("Sorting", EditorStyles.boldLabel);
                changedLayer = DrawSortingLayer(layer);
                var rect = EditorGUILayout.GetControlRect();
                var label = EditorGUI.BeginProperty(rect,
                    new GUIContent("Sorting Order", "Renderer 在同一 Sorting Layer 中的绘制顺序。"), order);
                var previousMixed = EditorGUI.showMixedValue;
                try
                {
                    EditorGUI.showMixedValue = order.hasMultipleDifferentValues;
                    EditorGUI.BeginChangeCheck();
                    var value = EditorGUI.IntField(rect, label, order.intValue);
                    if (EditorGUI.EndChangeCheck())
                        changedOrder = value;
                }
                finally
                {
                    EditorGUI.showMixedValue = previousMixed;
                    EditorGUI.EndProperty();
                }
            }
            if (changedLayer.HasValue || changedOrder.HasValue)
                ApplySortingValues(changedLayer, changedOrder);
        }

        private static int? DrawSortingLayer(SerializedProperty property)
        {
            var layers = SortingLayer.layers;
            var labels = new GUIContent[layers.Length];
            var selected = -1;
            for (var i = 0; i < layers.Length; i++)
            {
                labels[i] = new GUIContent(layers[i].name);
                if (layers[i].id == property.intValue)
                    selected = i;
            }

            var rect = EditorGUILayout.GetControlRect();
            var label = EditorGUI.BeginProperty(rect, new GUIContent("Sorting Layer", "Renderer 所属的排序层。"), property);
            var previousMixed = EditorGUI.showMixedValue;
            try
            {
                EditorGUI.showMixedValue = property.hasMultipleDifferentValues;
                EditorGUI.BeginChangeCheck();
                var changed = EditorGUI.Popup(rect, label, selected, labels);
                if (EditorGUI.EndChangeCheck() && changed >= 0 && changed < layers.Length)
                    return layers[changed].id;
                return null;
            }
            finally
            {
                EditorGUI.showMixedValue = previousMixed;
                EditorGUI.EndProperty();
            }
        }

        // Shared by the actual controls and integration tests. SerializedObject provides multi-edit,
        // Undo and Prefab override recording; do not assign renderer properties outside this transaction.
        internal bool ApplySortingValues(int? sortingLayerId, int? sortingOrder)
        {
            if (!sortingLayerId.HasValue && !sortingOrder.HasValue)
                return false;
            serializedObject.Update();
            var layer = serializedObject.FindProperty("m_SortingLayerID");
            var order = serializedObject.FindProperty("m_SortingOrder");
            if (layer == null || order == null)
                throw new InvalidOperationException("The selected Renderer does not expose serialized sorting fields.");
            if (sortingLayerId.HasValue)
                layer.intValue = sortingLayerId.Value;
            if (sortingOrder.HasValue)
                order.intValue = sortingOrder.Value;
            return serializedObject.ApplyModifiedProperties();
        }

        internal static void RepaintAll()
        {
            // Only our proxies are affected, including instances in locked and multiple Inspectors.
            foreach (var editor in new List<UPilotRendererSortingInspector>(Instances))
                if (editor != null)
                    editor.Repaint();
        }

        internal static string ProbeAvailability()
        {
            if (NativeTargetIndex == null || !NativeTargetIndex.CanWrite)
                return "Renderer Sorting 无法同步当前 Unity 版本的原生 Inspector 目标。";
            var pipeline = GraphicsSettings.currentRenderPipeline;
            if (pipeline == null)
                return ProbeTypes(typeof(UnityEditor.Editor).Assembly.GetName().Name,
                    "UnityEditor.MeshRendererEditor", "UnityEditor.SkinnedMeshRendererEditor");

            if (!IsUniversalPipeline(pipeline.GetType()))
                return "Renderer Sorting 当前仅适配 Built-in 和 URP 17.6.0 及以上版本。";

            var adapterError = ProbeTypes(UrpAdapterAssembly,
                "CodingRiver.UPilot.UPilotUrpMeshRendererSortingInspector",
                "CodingRiver.UPilot.UPilotUrpSkinnedMeshRendererSortingInspector");
            if (!string.IsNullOrEmpty(adapterError))
                return "Renderer Sorting 需要已加载的 URP 17.6.0+ Inspector 适配。";
            return ProbeTypes(UnityUrpEditorAssembly,
                "UnityEditor.Rendering.Universal.Renderer2DMeshEditor",
                "UnityEditor.Rendering.Universal.SkinnedMeshEditor2DURP");
        }

        private static bool IsUniversalPipeline(Type type)
        {
            for (; type != null; type = type.BaseType)
                if (type.FullName == UrpAssetType)
                    return true;
            return false;
        }

        private static string ProbeTypes(string assemblyName, params string[] typeNames)
        {
            foreach (var name in typeNames)
            {
                var type = FindLoadedType(assemblyName, name);
                if (type == null || !typeof(UnityEditor.Editor).IsAssignableFrom(type))
                    return "Renderer Sorting 无法找到兼容的官方 Inspector 或适配：" + name + "。";
            }
            return string.Empty;
        }

        private static Type FindLoadedType(string assemblyName, string typeName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
                if (assembly.GetName().Name == assemblyName)
                    return assembly.GetType(typeName, false);
            return null;
        }

        private static MethodInfo FindSceneGui(Type type)
        {
            for (; type != null && typeof(UnityEditor.Editor).IsAssignableFrom(type); type = type.BaseType)
            {
                var method = type.GetMethod("OnSceneGUI", BindingFlags.Instance | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (method != null)
                    return method;
            }
            return null;
        }

        private static MethodInfo FindSceneGuiEnabled(Type type)
        {
            for (; type != null && typeof(UnityEditor.Editor).IsAssignableFrom(type); type = type.BaseType)
            {
                var method = type.GetMethod("IsSceneGUIEnabled", BindingFlags.Static | BindingFlags.Public |
                    BindingFlags.NonPublic | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                if (method != null && method.ReturnType == typeof(bool))
                    return method;
            }
            return null;
        }
    }

    [CustomEditor(typeof(MeshRenderer))]
    [CanEditMultipleObjects]
    internal sealed class UPilotMeshRendererSortingInspector : UPilotRendererSortingInspector
    {
        protected override string NativeEditorTypeName => "UnityEditor.MeshRendererEditor";
    }

    [CustomEditor(typeof(SkinnedMeshRenderer))]
    [CanEditMultipleObjects]
    internal sealed class UPilotSkinnedMeshRendererSortingInspector : UPilotRendererSortingInspector
    {
        protected override string NativeEditorTypeName => "UnityEditor.SkinnedMeshRendererEditor";
    }
}
