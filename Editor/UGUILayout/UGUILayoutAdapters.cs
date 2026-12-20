// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace CodingRiver.UPilot.UGUILayout
{
    /// <summary>Explicit optional UI-package adapters; no package installation or arbitrary type lookup.</summary>
    public static class UGUILayoutAdapters
    {
        private static readonly Dictionary<string, Func<RectTransform, LayoutParameters, RectTransform>> Factories = new Dictionary<string, Func<RectTransform, LayoutParameters, RectTransform>>();
        private static readonly HashSet<Type> CaptureTypes = new HashSet<Type>();
        public static string[] WidgetNames => Factories.Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        public static IDisposable Register(string widget, Func<RectTransform, LayoutParameters, RectTransform> factory, Type captureComponent)
        {
            UGUILayoutRuntime.RequireMain(); if (string.IsNullOrEmpty(widget) || factory == null || captureComponent == null || !typeof(Component).IsAssignableFrom(captureComponent) || Factories.ContainsKey(widget)) throw new ArgumentException("UGUI_ADAPTER_INVALID");
            Factories.Add(widget, factory); CaptureTypes.Add(captureComponent); return new Registration(widget, captureComponent);
        }
        internal static bool Supports(string name) => Factories.ContainsKey(name);
        internal static RectTransform Create(string name, RectTransform parent, LayoutParameters parameters) => Factories[name](parent, parameters);
        internal static bool CanCapture(Type type) => CaptureTypes.Contains(type);
        private sealed class Registration : IDisposable
        {
            private readonly string widget; private readonly Type type;
            internal Registration(string name, Type component) { widget = name; type = component; }
            public void Dispose() { UGUILayoutRuntime.RequireMain(); Factories.Remove(widget); CaptureTypes.Remove(type); }
        }
    }
}
