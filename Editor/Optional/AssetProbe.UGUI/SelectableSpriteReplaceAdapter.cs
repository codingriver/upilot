using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Codingriver.AssetProbe.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.UI;

namespace CodingRiver.UPilot.AssetProbe
{
    [Serializable] public sealed class SelectableSpriteReplaceTarget
    {
        public string assetPath, objectId;
        public string[] states;
    }
    [Serializable] public sealed class SelectableSpriteReplaceParameters
    {
        public SelectableSpriteReplaceTarget[] targets;
        public AssetReferenceMapping[] mappings;
    }

    [InitializeOnLoad]
    public sealed class SelectableSpriteReplaceAdapter : IAssetOperationAdapter
    {
        private static readonly Dictionary<string, string> Fields = new Dictionary<string, string>(StringComparer.Ordinal) {
            { "highlightedSprite", "m_SpriteState.m_HighlightedSprite" }, { "pressedSprite", "m_SpriteState.m_PressedSprite" },
            { "selectedSprite", "m_SpriteState.m_SelectedSprite" }, { "disabledSprite", "m_SpriteState.m_DisabledSprite" } };
        private sealed class Provider : IAssetReferenceFieldProvider
        {
            public string Id => "selectable_state";
            public bool Available => true;
            public string UnavailableReason => null;
            public bool Accepts(UnityEngine.Object asset) => asset is Sprite;
            public IEnumerable<string> Properties(Component component) => component is Selectable ? Fields.Values : Enumerable.Empty<string>();
        }
        static SelectableSpriteReplaceAdapter()
        {
            AssetReferenceFieldProviders.Register(new Provider());
            AssetOperationService.Register(new SelectableSpriteReplaceAdapter());
        }
        public AssetOperationDescriptor Describe() => new AssetOperationDescriptor {
            id = "selectable_sprite_replace", label = "Selectable 状态 Sprite 替换", kind = "write", available = true,
            previewRequired = true, schema = AssetExecutionJson.Schema<SelectableSpriteReplaceParameters>(), parameterType = typeof(SelectableSpriteReplaceParameters).AssemblyQualifiedName,
            dependencies = new[] { "com.unity.ugui" }, targets = "Prefab 中明确 Selectable 组件的指定 SpriteState 字段",
            effects = "只修改指定状态的 Sprite 引用，复用 Prefab 来源、继承和正常保存验证",
            limitation = "不修改 transition、目标 Graphic 或未选状态；来源在范围外时不能写入；失败停止。" };

        public IEnumerator Preview(AssetOperationContext context, string parametersJson)
        {
            var request = AssetExecutionJson.Read<SelectableSpriteReplaceParameters>(parametersJson);
            if (request?.targets == null || request.targets.Length == 0) throw new ArgumentException("selectable_targets_required");
            var fields = new List<AssetFieldTarget>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var target in request.targets)
            {
                if (target == null || string.IsNullOrEmpty(target.objectId) || target.states == null || target.states.Length == 0)
                    throw new ArgumentException("selectable_target_states_required");
                AssetOperationAssets.RequireAssetPath(target.assetPath);
                foreach (string state in target.states)
                {
                    if (!Fields.TryGetValue(state ?? "", out string property)) throw new ArgumentException("unsupported_selectable_state: " + state);
                    if (!seen.Add(target.assetPath + "|" + target.objectId + "|" + property)) throw new ArgumentException("duplicate_selectable_state");
                    fields.Add(new AssetFieldTarget { assetPath = target.assetPath, objectId = target.objectId, propertyPath = property });
                }
            }
            return ReferenceReplaceOperation.Preview(context, new ReferenceReplaceParameters {
                paths = request.targets.Select(target => target.assetPath).Distinct(StringComparer.Ordinal).ToArray(), recursive = false,
                includeInactive = true, fieldAdapter = "selectable_state", mappings = request.mappings, fields = fields.ToArray() });
        }
        public IEnumerator Execute(AssetOperationContext context, object frozenPlan) => ReferenceReplaceOperation.Execute(context, frozenPlan);
    }
}
