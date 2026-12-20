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

namespace CodingRiver.UPilot.Flow.Acceptance
{
    [FlowStep("upilot.acceptance.cross_window_fixture", Subtitle = "跨窗口拖放夹具",
              Description = "Prepare or inspect isolated windows without sending input.")]
    public sealed class DropFixtureStep : FlowObjectStepBase
    {
        private const string Source = "drop.source", Target = "drop.target";
        protected override FlowArgumentSchema Arguments =>
            new FlowArgumentSchema()
                .String("action", required: true, allowed: new[] { "setup", "check", "close" })
                .String("variant", "asset")
                .String("path");
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Object(
            "payload", new FlowArgumentSchema().String("kind").StringArray("assetPaths").StringArray("gameObjectIds"));
        internal static FlowJsonValue List(string[] a) =>
            FlowJsonValue.ArrayValue(a.Select(FlowJsonValue.From).ToArray());
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext c)
        {
            var a = c.Arguments;
            var action = a.String("action");
            var variant = a.String("variant");
            EditorWindow Find(string key) =>
                c.Case.State.Contains(key) ? UPilotWindowInputRegistry.ResolveHandle(c.Case.State.Get(key).String())
                                           : null;
            if (action == "setup")
            {
                var size = new Vector2(280, 180);
                const float gap = 50;
                bool ambiguous = variant == "ambiguous";
                var groupSize = new Vector2(size.x * 2 + gap, ambiguous ? size.y * 2 + gap : size.y);
                var origin = FlowFixtureWindowPlacement.CenteredRect(groupSize).position;
                var targetPosition = origin + new Vector2(size.x + gap, 0);
                var from = ScriptableObject.CreateInstance<DropSourceProbeWindow>();
                from.ShowUtility();
                from.position = new Rect(origin, size);
                c.Case.State.Set(Source, UPilotWindowInputRegistry.Handle(from));
                if (variant == "uitk-source")
                {
                    from.rootVisualElement.Clear();
                    var region = new VisualElement { name = "source-region" };
                    region.style.flexGrow = 1;
                    from.rootVisualElement.Add(region);
                }
                var to = ScriptableObject.CreateInstance<DropTargetProbeWindow>();
                to.ShowUtility();
                to.position = new Rect(targetPosition, size);
                to.Build(variant);
                c.Case.State.Set(Target, UPilotWindowInputRegistry.Handle(to));
                if (ambiguous)
                {
                    var extra = ScriptableObject.CreateInstance<DropTargetProbeWindow>();
                    extra.ShowUtility();
                    extra.position = new Rect(targetPosition + new Vector2(0, size.y + gap), size);
                    c.Case.State.Set("drop.extra", UPilotWindowInputRegistry.Handle(extra));
                }
                var payload = FlowJsonValue.EmptyObject;
                if (variant == "gameobject")
                {
                    from.Scene = EditorSceneManager.NewPreviewScene();
                    from.Objects = new[] { new GameObject("first"), new GameObject("second") };
                    foreach (var go in from.Objects)
                        SceneManager.MoveGameObjectToScene(go, from.Scene);
                    payload = payload.With("kind", FlowJsonValue.From("gameobject"))
                                  .With("gameObjectIds", List(from.Objects
                                                                  .Select(x => UPilotEntityIds.ToWireId(x).ToString(
                                                                              CultureInfo.InvariantCulture))
                                                                  .ToArray()));
                }
                else
                {
                    var paths = new[] { "first.txt", "second.txt" }
                                    .Select(n => FileUtil.GetProjectRelativePath(
                                                Path.Combine(a.String("path"), n).Replace('\\', '/')))
                                    .ToArray();
                    if (paths.Any(x => AssetDatabase.LoadAssetAtPath<TextAsset>(x) == null))
                        throw new IOException("Fixture asset missing");
                    if (variant == "source-prepared")
                        from.ReadyAtMouseDown = paths.Select(AssetDatabase.LoadMainAssetAtPath).ToArray();
                    if (variant == "foreign-generic")
                    {
                        if (DragAndDrop.GetGenericData("upilot.acceptance.foreign-generic") != null)
                            throw new Exception("Existing generic drag fixture.");
                        DragAndDrop.SetGenericData("upilot.acceptance.foreign-generic", from);
                    }
                    if (variant == "foreign")
                    {
                        if (DragAndDrop.activeControlID != 0 || DragAndDrop.paths.Length != 0 ||
                            DragAndDrop.objectReferences.Length != 0)
                            throw new Exception("Unexpected live drag.");
                        from.ReadyAtMouseDown = new[] { AssetDatabase.LoadMainAssetAtPath(paths[0]) };
                        DragAndDrop.objectReferences = from.ReadyAtMouseDown;
                    }
                    payload = payload.With("kind", FlowJsonValue.From("asset")).With("assetPaths", List(paths));
                }
                c.Case.State.Set("drop.payload", payload);
                c.PublishOutput("payload", payload);
                Succeed();
                return;
            }
            var sw = Find(Source) as DropSourceProbeWindow;
            var tw = Find(Target) as DropTargetProbeWindow;
            if (action == "close")
            {
                try
                {
                    if (variant == "foreign-generic" && sw)
                    {
                        if (!ReferenceEquals(DragAndDrop.GetGenericData("upilot.acceptance.foreign-generic"), sw))
                            throw new Exception("Foreign generic drag was modified.");
                        DragAndDrop.SetGenericData("upilot.acceptance.foreign-generic", null);
                    }
                    if (variant == "foreign" && sw)
                    {
                        if (!DragAndDrop.objectReferences.SequenceEqual(sw.ReadyAtMouseDown))
                            throw new Exception("Foreign fixture payload altered.");
                        DragAndDrop.objectReferences = Array.Empty<Object>();
                    }
                    if (tw && variant != "asset" && variant != "normal")
                    {
                        bool hasUpdate = variant == "detach-before" || variant == "perform-no-receipt" ||
                                         variant == "source-prepared";
                        if (tw.Updates != (hasUpdate ? 1 : 0) || tw.Performs != (variant == "source-prepared" ? 1 : 0))
                            throw new Exception("Unexpected receiver edge counts for " + variant);
                    }
                }
                finally
                {
                    var extra = Find("drop.extra");
                    if (extra)
                        extra.Close();
                    if (tw)
                        tw.Close();
                    if (sw)
                        sw.Close();
                }
                if (Find(Source) || Find(Target))
                    throw new Exception("Fixture windows not released");
                Succeed();
                return;
            }
            if (variant == "source-prepared" && sw.SourceStarts != 1)
                throw new Exception("Prepared payload was not observed at source.");
            bool accept = variant != "reject" && variant != "ignore";
            if (!sw || !tw || tw.Updates != 1 || tw.Performs != (accept ? 1 : 0))
                throw new Exception("Receiver's independent event counts differ.");
            if (accept)
            {
                var expected = c.Case.State.Get("drop.payload");
                if (variant == "gameobject"
                        ? !tw.Received.SequenceEqual(sw.Objects.Cast<Object>())
                        : !tw.Received.Select(AssetDatabase.GetAssetPath)
                               .SequenceEqual(expected.Property("assetPaths").Items.Select(v => v.String())))
                    throw new Exception("Received objects or their order differ.");
            }
            Succeed();
        }
    }
}
