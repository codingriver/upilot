using System;
using System.Globalization;
using System.IO;
using System.Linq;
using CodingRiver.UPilot.Flow.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UIElements;
using Object = UnityEngine.Object;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UPilot.FileAndDrag.Acceptance")]

namespace CodingRiver.UPilot.Flow.Acceptance
{
    public sealed class DropSourceProbeWindow : EditorWindow
    {
        internal Object[] ReadyAtMouseDown;
        internal int SourceStarts;
        internal Scene Scene;
        internal GameObject[] Objects;
        public void CreateGUI()
        {
            var area = new IMGUIContainer(() =>
                                          {
                                              if (Event.current.type == EventType.MouseDown && ReadyAtMouseDown != null)
                                              {
                                                  DragAndDrop.PrepareStartDrag();
                                                  DragAndDrop.objectReferences = ReadyAtMouseDown;
                                                  SourceStarts++;
                                              }
                                              GUILayout.Label("Source");
                                          }) { name = "source-region" };
            area.style.flexGrow = 1;
            rootVisualElement.Add(area);
        }
        private void OnDisable()
        {
            if (Scene.IsValid())
                EditorSceneManager.ClosePreviewScene(Scene);
        }
    }
    public sealed class DropTargetProbeWindow : EditorWindow
    {
        internal string Kind;
        internal int Updates, Performs;
        internal Object[] Received;
        internal void Build(string kind)
        {
            Kind = kind;
            var r = rootVisualElement;
            r.Clear();
            VisualElement area;
            if (kind == "no-receipt")
                r.RegisterCallback<DragUpdatedEvent>(
                    e =>
                    {
                        DragAndDrop.visualMode = DragAndDropVisualMode.Copy;
                        e.StopImmediatePropagation();
                    },
                    TrickleDown.TrickleDown);
            if (kind == "perform-no-receipt")
                r.RegisterCallback<DragPerformEvent>(e => e.StopImmediatePropagation(), TrickleDown.TrickleDown);
            if (kind == "imgui")
                area = new IMGUIContainer(() =>
                                          {
                                              var e = Event.current;
                                              if (e.type == EventType.DragUpdated)
                                              {
                                                  UpdateDrop();
                                                  e.Use();
                                              }
                                              else if (e.type == EventType.DragPerform)
                                              {
                                                  PerformDrop();
                                                  e.Use();
                                              }
                                              GUILayout.Label("Drop here");
                                          });
            else
            {
                area = new VisualElement();
                area.RegisterCallback<DragUpdatedEvent>(e =>
                                                        {
                                                            UpdateDrop();
                                                            if (kind == "detach-before")
                                                                r.Clear();
                                                            e.StopPropagation();
                                                        });
                area.RegisterCallback<DragPerformEvent>(e =>
                                                        {
                                                            PerformDrop();
                                                            e.StopPropagation();
                                                            if (kind == "detach")
                                                                r.Clear();
                                                        });
            }
            area.name = "drop-zone";
            area.style.flexGrow = 1;
            r.Add(area);
            Repaint();
        }
        private void UpdateDrop()
        {
            Updates++;
            if (Kind != "ignore")
                DragAndDrop.visualMode = Kind == "reject" ? DragAndDropVisualMode.Rejected : DragAndDropVisualMode.Copy;
        }
        private void PerformDrop()
        {
            Performs++;
            Received = DragAndDrop.objectReferences.ToArray();
            DragAndDrop.AcceptDrag();
            var receipt = rootVisualElement.Q<Label>("drop-receipt");
            if (receipt != null)
                receipt.text = $"{Updates}/{Performs}/" + string.Join(",", Received.Select(AssetDatabase.GetAssetPath));
        }
    }
}

namespace CodingRiver.UPilot.Acceptance
{
    using Flow.Acceptance;

    public static class CrossWindowSession
    {
        // editor_drag_drop accepts imported Assets paths. Keep a single owned payload for this Case only.
        private const string PathName = "Assets/UPilot-Flow-CrossWindow.txt";
        private static DropTargetProbeWindow target;
        private static string owner, guid;

        public static void Open()
        {
            if (owner != null || Application.isPlaying || Resources.FindObjectsOfTypeAll<DropTargetProbeWindow>().Any() || File.Exists(PathName)
                || File.Exists(PathName + ".meta") || Directory.Exists(PathName))
                throw new InvalidOperationException("Cross-window fixture is occupied.");
            var run = UiFixtureSession.ActiveRun();
            using (var stream = File.Open(PathName, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream)) writer.Write(run);
            owner = run;
            AssetDatabase.ImportAsset(PathName, ImportAssetOptions.ForceSynchronousImport);
            guid = AssetDatabase.AssetPathToGUID(PathName);
            if (string.IsNullOrEmpty(guid) || !AssetDatabase.LoadAssetAtPath<TextAsset>(PathName))
                throw new IOException("Missing drag asset.");
            var origin = FlowFixtureWindowPlacement.CenteredRect(new Vector2(610, 180)).position;
            var size = new Vector2(280, 180);
            target = ScriptableObject.CreateInstance<DropTargetProbeWindow>();
            target.ShowUtility();
            target.position = new Rect(origin + new Vector2(330, 0), size);
            target.Build("normal");
            target.rootVisualElement.Add(new Label("Waiting") { name = "drop-receipt" });

            var reject = new VisualElement { name = "reject-zone", style = { height = 48 } };
            var rejection = new Label("0/0") { name = "reject-receipt" };
            int updates = 0, performs = 0;
            reject.RegisterCallback<DragUpdatedEvent>(evt => {
                DragAndDrop.visualMode = DragAndDropVisualMode.Rejected;
                rejection.text = $"{++updates}/{performs}";
                evt.StopPropagation();
            });
            reject.RegisterCallback<DragPerformEvent>(evt => {
                rejection.text = $"{updates}/{++performs}";
                evt.StopPropagation();
            });
            reject.Add(rejection);
            target.rootVisualElement.Add(reject);
        }

        public static bool Close()
        {
            if (owner == null) return true;
            if (owner != UiFixtureSession.ActiveRun()) throw new InvalidOperationException("Cross-window owner lost.");
            if (target) target.Close();
            if (string.IsNullOrEmpty(guid) || AssetDatabase.AssetPathToGUID(PathName) != guid ||
                !File.Exists(PathName) || File.ReadAllText(PathName) != owner || !AssetDatabase.DeleteAsset(PathName))
                throw new IOException("Cannot release the original cross-window payload.");
            owner = guid = null;
            return !target && !File.Exists(PathName) && !File.Exists(PathName + ".meta");
        }
    }
}
