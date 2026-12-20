using System;
using System.Globalization;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep(
        "upilot.editor_drag_drop", Subtitle = "跨窗口拖放 Unity 对象",
        Description =
            "向精确的另一个 EditorWindow 拖放声明的资源或场景对象，要求目标事件回执。由后续断言验证文档等实际效果。")]
    public sealed class EditorDragDropStep : FlowObjectStepBase
    {
        private static FlowArgumentSchema EndSchema() => new FlowArgumentSchema()
                                                             .Boolean("fixtureHost")
                                                             .String("inputHandle")
                                                             .String("windowType")
                                                             .String("elementName")
                                                             .Object("point", new FlowArgumentSchema()
                                                                                  .Number("x", min: 0, required: true)
                                                                                  .Number("y", min: 0, required: true));
        protected override FlowArgumentSchema Arguments =>
            new FlowArgumentSchema()
                .Object("source", EndSchema(), true)
                .Object("target", EndSchema(), true)
                .Object("payload",
                        new FlowArgumentSchema()
                            .String("kind", required: true, allowed: new[] { "asset", "gameobject" })
                            .StringArray("assetPaths", minItems: 1, maxItems: 16, uniqueItems: true)
                            .StringArray("gameObjectIds", minItems: 1, maxItems: 16, uniqueItems: true),
                        true)
                .String("expect", "performed", allowed: new[] { "performed", "notAccepted" });
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema()
                                                             .String("outcome")
                                                             .Integer("performCount")
                                                             .Integer("payloadCount")
                                                             .Boolean("updatedReceived")
                                                             .String("visualMode");
        protected override string[] AllowedModes => new[] { "edit" };
        protected override string[] Requirements => new[] { "authoritativeEditor", "writeAccess" };
        protected override bool OwnsTransientResource => true;
        private UPilotEditorDragGesture gesture;
        private UPilotEditorDragGesture.End source, target;
        private UnityEngine.Object[] objects;
        private string[] values;
        private bool asset;
        private string lifetime;
        private static void ValidateEnd(FlowJsonValue e)
        {
            if ((e.Boolean("fixtureHost") ? 1 : 0) + (e.String("inputHandle").Length > 0 ? 1 : 0) +
                        (e.String("windowType").Length > 0 ? 1 : 0) !=
                    1 ||
                e.Contains("fixtureHost") && !e.Boolean("fixtureHost") ||
                (e.Contains("point") ? 1 : 0) + (e.String("elementName").Length > 0 ? 1 : 0) != 1)
                throw new FormatException("FLOW_DROP_ENDPOINT_SELECTOR_INVALID");
        }
        protected override void ValidateArguments(FlowArgumentReader args)
        {
            var a = FlowAuthoringServices.ParseValue(args.ToJson());
            ValidateEnd(a.Property("source"));
            ValidateEnd(a.Property("target"));
            var p = a.Property("payload");
            bool asset = p.String("kind") == "asset";
            if (p.Contains("assetPaths") != asset || p.Contains("gameObjectIds") == asset)
                throw new FormatException("FLOW_DROP_PAYLOAD_KIND_MISMATCH");
            foreach (var value in p.Property(asset ? "assetPaths" : "gameObjectIds").Items.Select(x => x.String()))
            {
                if (asset ? !value.StartsWith("Assets/", StringComparison.Ordinal) || value.Contains("\\") ||
                                value.Contains(":") || value.Split('/').Any(x => x.Length == 0 || x == ".." || x == ".")
                          : !ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ||
                                id == 0)
                    throw new FormatException("FLOW_DROP_PAYLOAD_INVALID");
            }
        }
        private static UPilotEditorDragGesture.End End(FlowCommittedPhase phase, FlowJsonValue e)
        {
            EditorWindow w;
            if (e.Boolean("fixtureHost"))
                w = FlowStepServices.Current.ResolveReadyFlowUiHost(phase.RunId, phase.InstanceId, phase.ContextJson);
            else if (e.Contains("inputHandle"))
                w = UPilotWindowInputRegistry.ResolveHandle(e.String("inputHandle"));
            else
            {
                var matches = Resources.FindObjectsOfTypeAll<EditorWindow>()
                                  .Where(x => x.GetType().FullName == e.String("windowType"))
                                  .Take(2)
                                  .ToArray();
                if (matches.Length != 1)
                    throw new FlowStepException("FLOW_DROP_WINDOW_AMBIGUOUS",
                                                "Window type must match exactly one existing instance.");
                w = matches[0];
            }
            var point = e.Property("point");
            try
            {
                return UPilotEditorDragGesture.End.Bind(
                    w, e.Property("elementName")?.String(),
                    point == null ? (Vector2?)null : new Vector2((float)point.Number("x"), (float)point.Number("y")));
            }
            catch (InvalidOperationException failure)
                when (failure.Message.StartsWith("FLOW_DROP_", StringComparison.Ordinal))
            {
                throw new FlowStepException(failure.Message, "Cannot freeze the declared endpoint.", failure);
            }
        }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var a = context.Arguments;
            source = End(phase, a.Property("source"));
            target = End(phase, a.Property("target"));
            var p = a.Property("payload");
            asset = p.String("kind") == "asset";
            values = p.Property(asset ? "assetPaths" : "gameObjectIds").Items.Select(v => v.String()).ToArray();
            objects = UPilotEditorDragGesture.ResolvePayload(
                asset ? values : null,
                asset ? null : values.Select(v => ulong.Parse(v, CultureInfo.InvariantCulture)).ToArray());
            if (objects.Any(x => !x || (asset ? !AssetDatabase.Contains(x)
                                              : !(x is GameObject g) || !g.scene.IsValid() || !g.scene.isLoaded)))
                throw new FlowStepException("FLOW_DROP_PAYLOAD_INVALID", "Source references must resolve exactly.");
            lifetime = UPilotMcpServerManager.Instance.LifecycleSnapshot.ServiceLifetime;
            if (CanPreviewTarget)
            {
                Highlighting.HighlightTarget Endpoint(UPilotEditorDragGesture.End end, string label) =>
                    end.Region != end.Root ? Highlighting.HighlightTarget.EditorElement(end.Window, end.Region, label)
                        : Highlighting.HighlightTarget.WindowRect(end.Window, new Rect(end.Point - Vector2.one * 5, Vector2.one * 10), label);
                PreviewTargets(false, Endpoint(source, "拖拽源"), Endpoint(target, "放置目标"));
                if (((IFlowStepPresentation)this).WaitingForPresentation) return;
            }
            Deliver(phase, context);
        }

        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context) => Deliver(phase, context);

        private void Deliver(FlowCommittedPhase phase, FlowStepContext context)
        {
            var a = context.Arguments;
            source.Check();
            target.Check();
            void Guard() => RequireOriginalNativeContinuation(phase, lifetime);
            string Identity(UnityEngine.Object v)
            {
                if (!asset)
                    return UPilotEntityIds.ToWireId(v).ToString(CultureInfo.InvariantCulture);
                if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(v, out string guid, out long localId))
                    throw new FlowStepException("FLOW_DROP_PAYLOAD_INVALID", "Asset has no persistent identity.");
                return guid + ":" + localId.ToString(CultureInfo.InvariantCulture);
            }
            var receipt =
                FlowJsonValue.EmptyObject
                    .With("source", FlowJsonValue.From(UPilotWindowInputRegistry.Handle(source.Window)))
                    .With("target", FlowJsonValue.From(UPilotWindowInputRegistry.Handle(target.Window)))
                    .With("ticket", FlowJsonValue.From(phase.TicketId))
                    .With("sourceHit", FlowJsonValue.From(source.Hit.GetType().FullName + ":" + source.Region.name))
                    .With("targetHit", FlowJsonValue.From(target.Hit.GetType().FullName + ":" + target.Region.name))
                    .With("payload",
                          FlowJsonValue.ArrayValue(objects.Select(v => FlowJsonValue.From(Identity(v))).ToArray()));
            void Record(string edge) =>
                context.SaveCheckpoint(receipt.With("edge", FlowJsonValue.From(edge))
                                           .With("updated", FlowJsonValue.From((long)(gesture?.Updates ?? 0)))
                                           .With("performed", FlowJsonValue.From((long)(gesture?.Performs ?? 0))));
            context.SaveCheckpoint(receipt.With("edge", FlowJsonValue.From("bound")));
            try
            {
                gesture = new UPilotEditorDragGesture(source, target, asset ? values : null, objects, Guard, Record);
                gesture.Execute(a.String("expect", "performed") == "performed");
            }
            catch (Exception error)
            {
                throw new FlowStepException(
                    error.Message.StartsWith("FLOW_DROP_", StringComparison.Ordinal) ? error.Message
                                                                                     : "FLOW_DROP_DELIVERY_UNVERIFIED",
                    "Editor drag failed after " + (gesture?.Edge ?? "binding") + ": " + error.Message, error);
            }
            finally
            {
                if (gesture != null)
                    context.SaveCheckpoint(receipt.With("edge", FlowJsonValue.From(gesture.Edge))
                                               .With("updated", FlowJsonValue.From((long)gesture.Updates))
                                               .With("performed", FlowJsonValue.From((long)gesture.Performs)));
            }
            context.PublishOutput("outcome", gesture.Performs == 1 ? "performed" : "notAccepted");
            context.PublishOutput("updatedReceived", gesture.Updates == 1);
            context.PublishOutput("performCount", (long)gesture.Performs);
            context.PublishOutput("payloadCount", (long)objects.Length);
            context.PublishOutput("visualMode", gesture.Mode);
            Succeed();
        }
        public override string Restore(FlowStepContext context) => RestoreResultJson("Unsupported",
                                                                                     "FLOW_DROP_RELOAD_EFFECT_UNKNOWN");
        protected override void Release(FlowCommittedPhase phase)
        {
            if (gesture == null && LostAfterInput(phase.StepContext.Checkpoint))
                throw new FlowStepException("FLOW_DROP_RELEASE_UNVERIFIED",
                                            "Original gesture no longer exists after input.");
            try
            {
                gesture?.Dispose();
            }
            catch (InvalidOperationException e)
            {
                throw new FlowStepException("FLOW_DROP_RELEASE_UNVERIFIED", e.Message, e);
            }
        }
        private static bool LostAfterInput(FlowJsonValue checkpoint) =>
            checkpoint?.Kind == "object" && checkpoint.Contains("edge") && checkpoint.String("edge") != "bound";
    }
}
