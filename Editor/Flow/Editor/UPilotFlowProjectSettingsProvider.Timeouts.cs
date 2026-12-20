using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public static partial class UPilotFlowProjectSettingsProvider
    {
        private static bool _specialTimeouts = true;
        private static (string id, int milliseconds)[] _specialDefaults;
        private static void DrawSpecialStepTimeouts(UPilotFlowProjectSettings settings)
        {
            _specialTimeouts = EditorGUILayout.Foldout(_specialTimeouts, "专用 Step 默认超时（显式用例配置优先）", true);
            if (!_specialTimeouts) return;
            _specialDefaults ??= TypeCache.GetTypesWithAttribute<FlowStepAttribute>()
                .Where(type => type.IsClass && !type.IsAbstract && !type.ContainsGenericParameters
                    && typeof(IFlowStep).IsAssignableFrom(type) && type.GetConstructor(Type.EmptyTypes) != null)
                .Select(type => (FlowStepAttribute)Attribute.GetCustomAttribute(type, typeof(FlowStepAttribute), false))
                .Where(item => item != null && item.HasTimeoutOverride && !string.IsNullOrWhiteSpace(item.Id)
                    && !FlowTimeoutDefaults.IsModeStep(item.Id) && item.TimeoutSeconds > 0
                    && !double.IsInfinity(item.TimeoutSeconds) && item.TimeoutSeconds <= int.MaxValue / 1000d)
                .GroupBy(item => item.Id).Where(group => group.Count() == 1).OrderBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => (group.Key, checked((int)Math.Ceiling(group.First().TimeoutSeconds * 1000)))).ToArray();
            var overrides = settings.CaptureStepTimeoutOverrides();
            using (new EditorGUI.IndentLevelScope())
            foreach (var item in _specialDefaults)
            {
                int current = overrides.TryGetValue(item.id, out var custom) ? custom : item.milliseconds;
                int value = Seconds(item.id, current, "注册默认 " + item.milliseconds / 1000d + " 秒；本页覆盖注册值。模式切换 Step 使用环境模式准备配置。");
                if (current != value) settings.SetStepTimeoutOverride(item.id, value, item.milliseconds);
            }
        }
    }
}
