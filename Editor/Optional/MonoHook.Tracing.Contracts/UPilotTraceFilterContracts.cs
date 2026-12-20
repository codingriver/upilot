// -----------------------------------------------------------------------
// UPilot Editor - public UPilot Tracer filter extension contracts.
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
    public sealed class UPilotTraceFilterAttribute : Attribute
    {
        public string Id { get; }
        public string DisplayName { get; }
        public int Order { get; set; }

        public UPilotTraceFilterAttribute(string id, string displayName)
        {
            Id = id ?? string.Empty;
            DisplayName = displayName ?? string.Empty;
        }
    }

    public sealed class UPilotTraceFilterContext
    {
        public string PointId { get; }
        public UnityEngine.Object Target { get; }
        public GameObject GameObject { get; }
        public Component Component { get; }
        public string ObjectName { get; }
        public string HierarchyPath { get; }
        public string ScenePath { get; }
        public string ComponentType { get; }
        public string TargetType { get; }
        public string AssetPath { get; }
        public IReadOnlyList<string> AssetPaths { get; }
        private string _targetGlobalObjectId;
        private Func<string> _globalIdResolver;
        public string TargetGlobalObjectId
        {
            get
            {
                if (_globalIdResolver != null)
                {
                    _targetGlobalObjectId = _globalIdResolver() ?? string.Empty;
                    _globalIdResolver = null;
                }
                return _targetGlobalObjectId;
            }
        }
        public ulong TargetInstanceId { get; }
        public string EventSource { get; }
        public string MethodSignature { get; }
        public string Phase { get; }
        public bool IsPlaying { get; }
        public string BeforeValue { get; }
        public string AfterValue { get; }

        public UPilotTraceFilterContext(
            string pointId,
            UnityEngine.Object target,
            GameObject gameObject,
            Component component,
            string objectName,
            string hierarchyPath,
            string scenePath,
            string componentType,
            string methodSignature,
            string beforeValue,
            string afterValue,
            string phase = null,
            bool isPlaying = false)
            : this(
                pointId,
                target,
                gameObject,
                component,
                objectName,
                hierarchyPath,
                scenePath,
                componentType,
                methodSignature,
                beforeValue,
                afterValue,
                phase,
                isPlaying,
                null,
                null,
                null,
                0)
        {
        }

        public UPilotTraceFilterContext(
            string pointId,
            UnityEngine.Object target,
            GameObject gameObject,
            Component component,
            string objectName,
            string hierarchyPath,
            string scenePath,
            string componentType,
            string methodSignature,
            string beforeValue,
            string afterValue,
            string phase,
            bool isPlaying,
            string targetType,
            string targetGlobalObjectId,
            string eventSource,
            ulong targetInstanceId,
            Func<string> globalIdResolver = null)
            : this(pointId, target, gameObject, component, objectName, hierarchyPath, scenePath,
                componentType, methodSignature, beforeValue, afterValue, phase, isPlaying,
                targetType, targetGlobalObjectId, eventSource, targetInstanceId, null, null, globalIdResolver)
        {
        }

        public UPilotTraceFilterContext(
            string pointId,
            UnityEngine.Object target,
            GameObject gameObject,
            Component component,
            string objectName,
            string hierarchyPath,
            string scenePath,
            string componentType,
            string methodSignature,
            string beforeValue,
            string afterValue,
            string phase,
            bool isPlaying,
            string targetType,
            string targetGlobalObjectId,
            string eventSource,
            ulong targetInstanceId,
            string assetPath,
            string[] assetPaths,
            Func<string> globalIdResolver = null)
        {
            PointId = pointId ?? string.Empty;
            Target = target;
            GameObject = gameObject;
            Component = component;
            ObjectName = objectName ?? string.Empty;
            HierarchyPath = hierarchyPath ?? string.Empty;
            ScenePath = scenePath ?? string.Empty;
            ComponentType = componentType ?? string.Empty;
            TargetType = targetType ?? string.Empty;
            AssetPath = assetPath ?? string.Empty;
            AssetPaths = Array.AsReadOnly(assetPaths == null ? Array.Empty<string>() : (string[])assetPaths.Clone());
            _targetGlobalObjectId = targetGlobalObjectId ?? string.Empty;
            _globalIdResolver = string.IsNullOrEmpty(targetGlobalObjectId) ? globalIdResolver : null;
            TargetInstanceId = targetInstanceId;
            EventSource = eventSource ?? string.Empty;
            MethodSignature = methodSignature ?? string.Empty;
            Phase = phase ?? string.Empty;
            IsPlaying = isPlaying;
            BeforeValue = beforeValue ?? string.Empty;
            AfterValue = afterValue ?? string.Empty;
        }
    }

    public interface IUPilotTraceFilterProvider
    {
        bool Matches(UPilotTraceFilterContext context, string argument, out string reason);
    }

    public abstract class UPilotTraceFilterBase : IUPilotTraceFilterProvider
    {
        public abstract bool Matches(UPilotTraceFilterContext context, string argument, out string reason);
    }
}
