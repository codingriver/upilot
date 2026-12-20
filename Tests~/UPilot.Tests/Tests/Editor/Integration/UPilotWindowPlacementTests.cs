using System.Collections;
using NUnit.Framework;
using CodingRiver.UPilot.Flow.Editor;
using UnityEditor;
using UnityEngine;
using UnityEngine.TestTools;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotWindowPlacementProbe : EditorWindow { }

    public sealed class UPilotWindowPlacementTests
    {
        [UnityTest]
        public IEnumerator FlowFloatingFixtureOpensAtTheCurrentMainWindow()
        {
            var window = ScriptableObject.CreateInstance<UPilotWindowPlacementProbe>();
            try
            {
                var size = new Vector2(500, 440);
                FlowFixtureWindowPlacement.ShowUtility(window, size);
                yield return null;
                var mainWindow = EditorGUIUtility.GetMainWindowPosition();
                Assert.That(Vector2.Distance(window.position.center, mainWindow.center), Is.LessThan(3f));
                Assert.That(Vector2.Distance(window.position.size, size), Is.LessThan(3f));
            }
            finally
            {
                EditorWindowTestCleanup.Close(window);
            }
        }

        [UnityTest]
        public IEnumerator ReopenCentersOnMainWindowWhileAnOpenInstanceStaysInPlace()
        {
            const string title = "UPilot window placement test";
            var minimumSize = new Vector2(200, 140);
            var openingSize = new Vector2(320, 220);
            UPilotWindowPlacementProbe window = null;
            try
            {
                window = UPilotWindowPlacement.Open<UPilotWindowPlacementProbe>(title, minimumSize, openingSize);
                yield return null;
                var mainWindow = EditorGUIUtility.GetMainWindowPosition();
                Assert.That(Vector2.Distance(window.position.size, openingSize), Is.LessThan(3f));
                Assert.That(Vector2.Distance(window.position.center, mainWindow.center), Is.LessThan(3f));

                window.position = new Rect(window.position.position - new Vector2(64, 0), new Vector2(280, 180));
                yield return null;
                var moved = window.position;
                Assert.That(Vector2.Distance(moved.center, mainWindow.center), Is.GreaterThan(20f));
                Assert.That(UPilotWindowPlacement.Open<UPilotWindowPlacementProbe>(title, minimumSize, openingSize), Is.SameAs(window));
                Assert.That(window.position, Is.EqualTo(moved));

                EditorWindowTestCleanup.Close(window);
                yield return null;
                window = UPilotWindowPlacement.Open<UPilotWindowPlacementProbe>(title, minimumSize);
                yield return null;
                Assert.That(Vector2.Distance(window.position.center, mainWindow.center), Is.LessThan(3f));
                Assert.That(Vector2.Distance(window.position.size, moved.size), Is.LessThan(3f));
            }
            finally
            {
                EditorWindowTestCleanup.Close(window);
            }
        }
    }
}
