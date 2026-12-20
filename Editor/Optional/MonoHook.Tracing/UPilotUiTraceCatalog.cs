// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot
{
    /// <summary>Optional UI packages register explicit descriptors here; engine tracing has no UGUI dependency.</summary>
    public static class UPilotUiTraceCatalog
    {
        private static readonly Dictionary<string, UPilotUiTraceProperty> Properties = new Dictionary<string, UPilotUiTraceProperty>(StringComparer.Ordinal);
        static UPilotUiTraceCatalog()
        {
            Add<RectTransform>("anchoredPosition", o => o.anchoredPosition);
            Add<RectTransform>("anchoredPosition3D", o => o.anchoredPosition3D);
            Add<RectTransform>("sizeDelta", o => o.sizeDelta);
            Add<RectTransform>("anchorMin", o => o.anchorMin);
            Add<RectTransform>("anchorMax", o => o.anchorMax);
            Add<RectTransform>("pivot", o => o.pivot);
            Add<RectTransform>("offsetMin", o => o.offsetMin);
            Add<RectTransform>("offsetMax", o => o.offsetMax);
            Add<CanvasGroup>("alpha", o => o.alpha);
            Add<CanvasGroup>("interactable", o => o.interactable);
            Add<CanvasGroup>("blocksRaycasts", o => o.blocksRaycasts);
            Register(new UPilotUiTraceProperty("RectTransform.SetSizeWithCurrentAnchors", typeof(RectTransform),
                typeof(RectTransform).GetMethod("SetSizeWithCurrentAnchors", new[] { typeof(RectTransform.Axis), typeof(float) }),
                o => RectState((RectTransform)o),
                a => "axis=" + (int)(RectTransform.Axis)a[0] + ";size=" + UPilotUiTraceProperty.Encode(a[1])));
            Register(new UPilotUiTraceProperty("RectTransform.SetInsetAndSizeFromParentEdge", typeof(RectTransform),
                typeof(RectTransform).GetMethod("SetInsetAndSizeFromParentEdge", new[] { typeof(RectTransform.Edge), typeof(float), typeof(float) }),
                o => RectState((RectTransform)o),
                a => "edge=" + (int)(RectTransform.Edge)a[0] + ";inset=" + UPilotUiTraceProperty.Encode(a[1]) + ";size=" + UPilotUiTraceProperty.Encode(a[2])));
        }

        private static string RectState(RectTransform r) => "sizeDelta=" + UPilotUiTraceProperty.Encode(r.sizeDelta) +
            ";anchoredPosition=" + UPilotUiTraceProperty.Encode(r.anchoredPosition) + ";anchorMin=" + UPilotUiTraceProperty.Encode(r.anchorMin) + ";anchorMax=" + UPilotUiTraceProperty.Encode(r.anchorMax);

        public static void Add<T>(string property, Func<T, object> read) where T : Component =>
            Register(new UPilotUiTraceProperty(typeof(T).Name + "." + property, typeof(T),
                typeof(T).GetProperty(property)?.GetSetMethod(true), o => read((T)o)));

        public static void Register(UPilotUiTraceProperty property)
        {
            if (property == null) throw new ArgumentNullException(nameof(property));
            if (Properties.ContainsKey(property.Name)) throw new InvalidOperationException("Duplicate UI property: " + property.Name);
            Properties.Add(property.Name, property);
        }

        internal static UPilotUiTraceProperty Get(string name) => Properties.TryGetValue(name, out var property)
            ? property : throw new ArgumentException("Unknown UI property: " + name);

        public static UPilotUiTraceCapability[] Describe() => Properties.Values.OrderBy(p => p.Name, StringComparer.Ordinal).Select(p =>
        {
            bool supported = UPilotMonoHookController.CanInstallUiMethod(p.Method, out var reason);
            return new UPilotUiTraceCapability { propertyName = p.Name, componentType = p.ComponentType.FullName,
                methodSignature = p.Method?.ToString() ?? "", managedCallSupported = supported,
                callReason = supported ? "" : reason, sampledDeltaSupported = true };
        }).ToArray();
    }
}
