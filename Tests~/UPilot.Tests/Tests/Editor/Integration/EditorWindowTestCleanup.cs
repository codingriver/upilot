using System.Reflection;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    internal static class EditorWindowTestCleanup
    {
        internal static void Close(EditorWindow window)
        {
            if (window == null) return;
            // DestroyImmediate(EditorWindow) alone leaves a floating HostView/ContainerWindow.
            // Capture only this test-owned host; never close other windows by type or title.
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            var parent = (Object)typeof(EditorWindow).GetField("m_Parent", flags).GetValue(window);
            bool floating = parent != null && !window.docked;
            var container = floating ? (Object)parent.GetType().GetProperty("window", flags).GetValue(parent) : null;
            // This Editor version's Close dereferences m_Parent for never-shown instances.
            // There is no native host to close in that case.
            if (parent == null) Object.DestroyImmediate(window);
            else window.Close();
            Assert.That(window == null, Is.True, "The test-owned EditorWindow must be destroyed by Close.");
            if (!floating) return; // Docked windows share a host with other tabs.
            Assert.That(parent == null, Is.True, "The test-owned floating HostView must be destroyed.");
            Assert.That(container == null, Is.True, "The test-owned native window container must be destroyed.");
        }
    }
}
