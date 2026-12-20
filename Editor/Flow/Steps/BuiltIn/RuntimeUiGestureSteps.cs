using System;
using System.Collections.Generic;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public abstract class RuntimeUiGestureStepBase : FlowObjectStepBase, IFlowStepMetadataProvider
    {
        protected abstract string ActionName { get; }
        protected override string PhasePrefix => "runtimeUi." + ActionName;
        protected override string ArgumentInvalidCode => "RUNTIME_UI_ARGUMENT_INVALID";
        protected override string[] AllowedModes => new[] { "play" };
        protected override string[] Requirements => new[] { "freshEditorState", "writeAccess", "runtimeUiBackend" };
        protected override bool OwnsTransientResource => session?.NeedsRelease == true;
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema()
            .Boolean("dispatched").Boolean("businessEffectVerified").Object("targetIdentity", new FlowArgumentSchema()
                .String("domain").String("instanceId").String("sceneHandle")).Number("actualDurationMs")
            .Integer("actualMoveCount").Integer("clickCount").Integer("scrollCount").Boolean("releaseVerified");

        public new FlowStepMetadata DescribeMetadata()
        {
            var metadata = base.DescribeMetadata();
            metadata.resourceClaims = new[] { "runtimeUiInput" };
            metadata.completionKind = ActionName == "scroll_to" ? "observedResult" : "eventDispatch";
            return metadata;
        }

        static FlowArgumentSchema Selector() => new FlowArgumentSchema().String("scenePath").String("sceneGuid")
            .String("sceneHandle").String("hierarchyPath").StringArray("hierarchy").String("instanceId").String("globalObjectId");
        static FlowArgumentSchema Point() => new FlowArgumentSchema()
            .Number("x", min: 0, max: 1, required: true).Number("y", min: 0, max: 1, required: true);
        protected override FlowArgumentSchema Arguments
        {
            get
            {
                var a = new FlowArgumentSchema().String("backend", required: true, allowed: new[] { "ugui", "uitoolkit" }).String("elementName")
                    .Object("target", Selector(), true);
                if (ActionName == "drag" || ActionName == "swipe")
                {
                    bool swipe = ActionName == "swipe";
                    a.Integer("durationMs", swipe ? 300 : 500, 1, int.MaxValue).Integer("steps", swipe ? 8 : 10, 2, 16384)
                        .String("easing", "linear", allowed: new[] { "linear", "easeIn", "easeOut" });
                    return swipe ? a.String("direction", required: true, allowed: new[] { "up", "down", "left", "right" })
                        .Number("distance", .6, 0, 1) : a.Object("start", Point()).Object("end", Point()).Object("endTarget", Selector()).String("endElementName");
                }
                return ActionName switch {
                    "long_press" => a.Integer("durationMs", 1000, 1, int.MaxValue).Boolean("dispatchClick", false),
                    "double_click" => a.Integer("intervalMs", 150, 1, 299),
                    "scroll" => a.Number("deltaX", 0, -float.MaxValue, float.MaxValue).Number("deltaY", 0, -float.MaxValue, float.MaxValue)
                        .Integer("repeat", 1, 1, 16384).Integer("intervalMs", 100, 0, int.MaxValue).Object("point", Point()),
                    "scroll_to" => a.String("mode", required: true, allowed: new[] { "normalized", "item" })
                        .Number("horizontal", min: 0, max: 1).Number("vertical", min: 0, max: 1)
                        .Object("itemTarget", Selector()).String("itemElementName").String("alignment", allowed: new[] { "start", "center", "end", "nearest" }),
                    _ => throw new InvalidOperationException(ActionName)
                };
            }
        }

        static FlowObjectSelector ParseSelector(FlowJsonValue value) =>
            FlowTargetJson.Selector(FlowStepJsonCodec.ParseObject(value.ToJson()));
        protected override void ValidateArguments(FlowArgumentReader args)
        {
            var a = FlowAuthoringServices.ParseValue(args.ToJson());
            foreach (var key in new[] { "target", "endTarget", "itemTarget" })
                if (a.Contains(key)) ParseSelector(a.Property(key));
            bool toolkit = a.String("backend") == "uitoolkit";
            foreach (var key in new[] { "elementName", "endElementName", "itemElementName" })
                if (a.Contains(key) && (!toolkit || string.IsNullOrWhiteSpace(a.String(key))))
                    throw new FormatException(key + " requires a nonempty UI Toolkit element name.");
            if (toolkit && (!a.Contains("elementName") || a.Contains("itemTarget") ||
                a.Contains("endTarget") && !a.Contains("endElementName")))
                throw new FormatException("UI Toolkit requires elementName and named destinations.");
            if (ActionName == "drag" && !a.Contains("end") && !a.Contains(toolkit ? "endElementName" : "endTarget"))
                throw new FormatException("drag requires end or a destination.");
            if (ActionName == "swipe" && (args.Number("distance") <= 0 || args.Number("distance") >= 1))
                throw new FormatException("distance must be strictly between zero and one.");
            if (ActionName == "scroll" && (float)args.Number("deltaX") == 0 && (float)args.Number("deltaY") == 0)
                throw new FormatException("Expected a nonzero scroll delta.");
            if (ActionName == "scroll_to")
            {
                bool item = a.String("mode") == "item";
                if (a.Contains(toolkit ? "itemElementName" : "itemTarget") != item || (a.Contains("horizontal") || a.Contains("vertical")) == item ||
                    !item && a.Contains("alignment")) throw new FormatException("Choose one item or normalized axes according to mode.");
            }
        }

        RuntimeUiGestureSession session;
        string lifetime;
        GameObject target, destination;
        FlowObjectSelector sourceSelector, endSelector;
        readonly HashSet<string> tickets = new();
        [Serializable] sealed class Evidence
        {
            public FlowObjectBinding targetIdentity, destinationIdentity;
            public RuntimeUiGestureReceipt receipt;
        }
        readonly Evidence evidence = new();

        static Vector2 ReadPoint(FlowJsonValue p) => p == null ? Vector2.one * .5f : new Vector2((float)p.Number("x"), (float)p.Number("y"));

        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            lifetime = FlowStepServices.Current.CurrentFlowServiceLifetime;
            RequireOriginalNativeContinuation(phase, lifetime);
            RuntimeUiAutomationService.RequirePlayMode();
            var a = context.Arguments;
            sourceSelector = ParseSelector(a.Property("target"));
            target = FlowTargetService.ResolveObject(sourceSelector);
            evidence.targetIdentity = FlowTargetService.BindObject(target);
            var to = a.Property("endTarget") ?? a.Property("itemTarget");
            if (to != null)
            {
                endSelector = ParseSelector(to);
                destination = FlowTargetService.ResolveObject(endSelector);
                evidence.destinationIdentity = FlowTargetService.BindObject(destination);
            }
            var plan = new RuntimeUiGesturePlan {
                elementName = a.String("elementName"), endElementName = a.String("endElementName", null),
                itemElementName = a.String("itemElementName", null),
                action = ActionName, start = ReadPoint(a.Property(ActionName == "scroll" ? "point" : "start")),
                end = ReadPoint(a.Property("end")), easing = a.String("easing"), durationMs = (int)a.Integer("durationMs"),
                steps = (int)a.Integer("steps"), repeat = (int)a.Integer("repeat"), intervalMs = (int)a.Integer("intervalMs"),
                delta = new Vector2((float)a.Number("deltaX"), (float)a.Number("deltaY")),
                dispatchClick = a.Boolean("dispatchClick"), alignment = a.String("alignment", "nearest")
            };
            if (a.Contains("horizontal")) plan.horizontal = (float)a.Number("horizontal");
            if (a.Contains("vertical")) plan.vertical = (float)a.Number("vertical");
            if (ActionName == "swipe")
            {
                var dir = a.String("direction") switch { "up" => Vector2.up, "down" => Vector2.down,
                    "left" => Vector2.left, _ => Vector2.right };
                var offset = dir * ((float)a.Number("distance") * .5f);
                plan.start -= offset;
                plan.end += offset;
            }
            try { session = RuntimeUiAutomationService.BindGesture(a.String("backend"), target, destination, plan); }
            catch (RuntimeUiAutomationException e) { throw new FlowStepException(e.Code, e.Message, e); }
            evidence.receipt = session.Receipt;
            Save(phase);
        }

        void Save(FlowCommittedPhase phase) => SaveCheckpoint(phase.RunId, phase.InstanceId, JsonUtility.ToJson(evidence));

        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (session == null || !tickets.Add(phase.TicketId))
                throw new FlowStepException("RUNTIME_UI_GESTURE_REPLAY", "Gesture binding lost or ticket already consumed.");
            void Guard()
            {
                RequireOriginalNativeContinuation(phase, lifetime);
                RuntimeUiAutomationService.RequirePlayMode();
            }
            Guard();
            if (FlowTargetService.ResolveObject(sourceSelector, evidence.targetIdentity) != target ||
                endSelector != null && FlowTargetService.ResolveObject(endSelector, evidence.destinationIdentity) != destination)
                throw new FlowStepException("RUNTIME_UI_TARGET_STALE", "Original gesture objects changed.");
            try { if (!session.Advance(Guard)) return; }
            catch (RuntimeUiAutomationException e) { throw new FlowStepException(e.Code, e.Message, e); }
            finally { Save(phase); }
            var r = session.Receipt;
            OutputJson(phase, "targetIdentity", JsonUtility.ToJson(evidence.targetIdentity));
            Output(phase, "dispatched", r.dispatched);
            Output(phase, "businessEffectVerified", false);
            Output(phase, "releaseVerified", r.releaseVerified);
            Output(phase, "actualDurationMs", r.actualDurationMs);
            Output(phase, "actualMoveCount", (long)r.actualMoveCount);
            Output(phase, "scrollCount", (long)r.scrollCount);
            Output(phase, "clickCount", (long)r.clickCount);
            Succeed();
        }

        protected override void Release(FlowCommittedPhase phase)
        {
            try
            {
                session.Release(() => {
                    RequireOriginalNativeContinuation(phase, lifetime);
                    RuntimeUiAutomationService.RequirePlayMode();
                });
            }
            catch (Exception e) { throw new FlowStepException("RUNTIME_UI_GESTURE_RELEASE_UNVERIFIED", "Cannot confirm gesture release.", e); }
            finally { Save(phase); }
        }
    }

    [FlowStep("upilot.runtime_ui_drag", Subtitle = "拖拽运行时 UI 控件", Description = "跨帧拖动，跨元素拖放核对指定终点。", PollIntervalSeconds = 0)]
    public sealed class RuntimeUiDragStep : RuntimeUiGestureStepBase { protected override string ActionName => "drag"; }
    [FlowStep("upilot.runtime_ui_swipe", Subtitle = "滑动运行时 UI 控件", Description = "按指针方向和相对距离跨帧滑动。", PollIntervalSeconds = 0)]
    public sealed class RuntimeUiSwipeStep : RuntimeUiGestureStepBase { protected override string ActionName => "swipe"; }
    [FlowStep("upilot.runtime_ui_scroll", Subtitle = "滚动运行时 UI 控件", Description = "向原始滚动处理器派发滚轮事件。", PollIntervalSeconds = 0)]
    public sealed class RuntimeUiScrollStep : RuntimeUiGestureStepBase { protected override string ActionName => "scroll"; }
    [FlowStep("upilot.runtime_ui_long_press", Subtitle = "长按运行时 UI 控件", Description = "保持按压后释放，默认不点击。", PollIntervalSeconds = 0)]
    public sealed class RuntimeUiLongPressStep : RuntimeUiGestureStepBase { protected override string ActionName => "long_press"; }
    [FlowStep("upilot.runtime_ui_double_click", Subtitle = "双击运行时 UI 控件", Description = "在双击时间窗口内向原控件派发两次点击。", PollIntervalSeconds = 0)]
    public sealed class RuntimeUiDoubleClickStep : RuntimeUiGestureStepBase { protected override string ActionName => "double_click"; }
    [FlowStep("upilot.runtime_ui_scroll_to", Subtitle = "定位运行时 UI 列表", Description = "设置 ScrollRect 或 ScrollView 位置并跨帧验证，不派发手势。", PollIntervalSeconds = 0)]
    public sealed class RuntimeUiScrollToStep : RuntimeUiGestureStepBase { protected override string ActionName => "scroll_to"; }
}
