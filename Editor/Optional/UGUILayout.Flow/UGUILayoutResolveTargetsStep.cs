// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.UGUILayout
{
    [FlowStep("upilot.ugui.resolve_targets", Subtitle = "解析 UGUI 布局目标", Description = "按同一普通场景中的精确层级路径解析 RectTransform，输出有序布局 ID。")]
    public sealed class UGUILayoutResolveTargetsStep : UGUILayoutFlowStepBase, IFlowReadOnlyStep
    {
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string PhasePrefix => "ugui.resolveTargets";
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema()
            .String("scenePath").String("sceneGuid").String("sceneHandle")
            .StringArray("hierarchyPaths", minItems: 1, maxItems: 200, required: true, uniqueItems: true);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema()
            .StringArray("targetIds", minItems: 1, maxItems: 200).String("targetId");

        private static FlowObjectSelector Selector(string path, string guid, string handle, string hierarchy) =>
            new FlowObjectSelector { scenePath = path, sceneGuid = guid, sceneHandle = handle, hierarchyPath = hierarchy };

        protected override void ValidateArguments(FlowArgumentReader args)
        {
            foreach (string hierarchy in args.Strings("hierarchyPaths", maxItems: 200))
                FlowTargetService.ValidateSelector(Selector(args.String("scenePath"), args.String("sceneGuid"),
                    args.String("sceneHandle"), hierarchy));
        }

        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var a = context.Arguments;
            using (Authorize(context))
            {
                if (!UGUILayoutRuntime.Enabled) throw new FlowStepException("UGUI_PLUGIN_DISABLED", "UGUI Layout is disabled.");
                if (UGUILayoutRuntime.Busy) throw new FlowStepException("UGUI_BUSY", "UGUI Layout is busy.");
                var targets = a.Property("hierarchyPaths").Items.Select(path =>
                {
                    var selector = Selector(a.String("scenePath"), a.String("sceneGuid"), a.String("sceneHandle"), path.String());
                    var obj = FlowTargetService.ResolveObject(selector);
                    if (!(obj.transform is RectTransform rect))
                        throw new FlowStepException("UGUI_TARGET_MISSING", "Expected a RectTransform at " + path.String());
                    return rect;
                }).ToArray();
                if (targets.Distinct().Count() != targets.Length)
                    throw new FlowStepException("UGUI_TARGETS_REQUIRED", "Layout targets must be distinct.");
                var ids = targets.Select(rect => FlowJsonValue.From(UGUILayoutIdentity.Id(rect))).ToArray();
                context.PublishOutput("targetIds", FlowJsonValue.ArrayValue(ids));
                if (ids.Length == 1) context.PublishOutput("targetId", ids[0]);
                Succeed();
            }
        }
    }
}
