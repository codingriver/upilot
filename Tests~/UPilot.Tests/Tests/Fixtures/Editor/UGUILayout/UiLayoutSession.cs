using System;
using CodingRiver.UPilot.Flow;
using CodingRiver.UPilot.UGUILayout;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace CodingRiver.UPilot.Acceptance
{
    public static class UiLayoutSession
    {
        private static Scene scene;
        private static RectTransform first, second, third;
        private static string run;

        public static string Open()
        {
            if (run != null || Application.isPlaying || !UGUILayoutRuntime.Enabled || UGUILayoutRuntime.Busy)
                throw new InvalidOperationException("An idle enabled Layout plugin in EditMode is required.");
            run = UiFixtureSession.ActiveRun();
            scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
            var canvas = new GameObject("Layout", typeof(RectTransform), typeof(Canvas));
            SceneManager.MoveGameObjectToScene(canvas, scene);
            canvas.GetComponent<Canvas>().renderMode = RenderMode.WorldSpace;
            var root = (RectTransform)canvas.transform;
            root.sizeDelta = new Vector2(640, 360);
            RectTransform Card(string name, float x, float y)
            {
                var go = new GameObject(name, typeof(RectTransform), typeof(Image));
                SceneManager.MoveGameObjectToScene(go, scene);
                var card = (RectTransform)go.transform;
                card.SetParent(root, false);
                card.sizeDelta = new Vector2(80, 40);
                card.anchoredPosition = new Vector2(x, y);
                return card;
            }
            first = Card("A", -160, 0);
            second = Card("B", 50, 20);
            third = Card("C", 160, 50);
            return FlowTargetService.SceneId(scene);
        }

        public static string OpenAmbiguous()
        {
            var handle = Open();
            third.name = second.name;
            return handle;
        }

        public static string[] CardIds()
        {
            if (run != UiFixtureSession.ActiveRun() || !first || !second || !third)
                throw new InvalidOperationException("Lost the layout fixture.");
            return new[] { UGUILayoutIdentity.Id(first), UGUILayoutIdentity.Id(second), UGUILayoutIdentity.Id(third) };
        }

        public static bool Close()
        {
            if (run == null) return true;
            if (run != UiFixtureSession.ActiveRun() || !scene.IsValid() || !scene.isLoaded)
                throw new InvalidOperationException("Layout fixture identity lost.");
            if (!EditorSceneManager.CloseScene(scene, true) || scene.isLoaded || first || second || third) return false;
            run = null;
            return true;
        }
    }
}
