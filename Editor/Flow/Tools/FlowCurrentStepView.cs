using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Displays the committed current Step in Game views during PlayMode.</summary>
    [InitializeOnLoad]
    internal static class FlowCurrentStepView
    {
        private const string DiagnosticScope = "Flow.CurrentStepView";
        internal const string LabelName = "upilot-flow-current-step";
        private const double SampleInterval = 0.1;
        private const float Margin = 8;
        private static readonly Type GameViewType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView");
        // GameView is internal in both supported Editor generations. Its content rect accounts for the native toolbar.
        private static readonly PropertyInfo GameViewContent = GameViewType?.GetProperty("viewInWindow",
            BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly Dictionary<EditorWindow, ProgressPanel> Panels = new();
        private static readonly List<EditorWindow> ClosedWindows = new();
        private static bool s_enabled;
        private static double s_nextSample;
        private static FlowActiveStepDisplay s_step;

        static FlowCurrentStepView()
        {
            if (Application.isBatchMode || AssetDatabase.IsAssetImportWorkerProcess()) return;
            UPilotFlowProjectSettings.CurrentStepViewSettingSaved += ApplySetting;
            AssemblyReloadEvents.beforeAssemblyReload += Shutdown;
            EditorApplication.quitting += Shutdown;
            ApplySetting(UPilotFlowProjectSettings.instance.ShowCurrentStepInView);
        }

        private static void ApplySetting(bool enabled)
        {
            if (s_enabled == enabled) return;
            s_enabled = enabled;
            if (enabled)
            {
                EditorApplication.playModeStateChanged += OnModeChanged;
                if (EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode)
                    OnModeChanged(PlayModeStateChange.EnteredPlayMode);
            }
            else
            {
                EditorApplication.update -= Sample;
                EditorApplication.playModeStateChanged -= OnModeChanged;
                Clear();
                FlowExecutionService.CloseFlowPresentationDiagnostics(DiagnosticScope);
            }
        }

        private static void OnModeChanged(PlayModeStateChange state)
        {
            EditorApplication.update -= Sample;
            Clear();
            if (state != PlayModeStateChange.EnteredPlayMode) return;

            s_nextSample = 0;
            EditorApplication.update += Sample;
        }

        private static void Shutdown()
        {
            UPilotFlowProjectSettings.CurrentStepViewSettingSaved -= ApplySetting;
            AssemblyReloadEvents.beforeAssemblyReload -= Shutdown;
            EditorApplication.quitting -= Shutdown;
            ApplySetting(false);
        }

        private static void Sample()
        {
            double now = EditorApplication.timeSinceStartup;
            if (now < s_nextSample) return;
            s_nextSample = now + SampleInterval;
            try
            {
                if (!EditorApplication.isPlaying || !EditorApplication.isPlayingOrWillChangePlaymode)
                {
                    Clear();
                    return;
                }

                s_step = FlowExecutionService.ReadActiveStepForDisplay(s_step);
                RemoveClosedWindows();
                if (s_step == null)
                {
                    foreach (var panel in Panels.Values) panel.Hide();
                    return;
                }
                UpdateGameViews(FlowExecutionService.ClockNow);
            }
            catch (Exception error)
            {
                Clear();
                FlowExecutionService.ReportFlowPresentationFailure(DiagnosticScope, "更新视图中的当前 Flow Step 标签", error);
            }
        }

        private static void RemoveClosedWindows()
        {
            foreach (var entry in Panels)
                if (!entry.Key) ClosedWindows.Add(entry.Key);
            foreach (var window in ClosedWindows)
            {
                Panels[window].RemoveFromHierarchy();
                Panels.Remove(window);
            }
            ClosedWindows.Clear();
        }

        private static void UpdateGameViews(long now)
        {
            if (GameViewType == null) return;
            foreach (var item in Resources.FindObjectsOfTypeAll(GameViewType))
            {
                if (item is not EditorWindow window || !window) continue;
                var root = window.rootVisualElement;
                if (root.panel == null || !(root.layout.width > 0)) continue;

                float top = (GameViewContent?.GetValue(window) is Rect content ? content.yMin : 24) + Margin;
                if (!Panels.TryGetValue(window, out var panel))
                {
                    panel = new ProgressPanel();
                    Panels.Add(window, panel);
                }
                if (panel.parent != root) root.Add(panel);
                if (panel.style.top.value.value != top) panel.style.top = top;
                panel.Show(s_step, root.layout.width, now);
            }
        }

        private sealed class ProgressPanel : VisualElement
        {
            private const float Padding = 8;
            private const float ToggleWidth = 24;
            private const float TimerWidth = 60;
            private readonly Label _suite = Row(), _test = Row(), _step = Row();
            private readonly Label _suiteTime = Timer(), _stepTime = Timer();
            private readonly VisualElement _viewport = new() { pickingMode = PickingMode.Ignore };
            private readonly VisualElement _content = new() { pickingMode = PickingMode.Ignore };
            private readonly Button _toggle;
            private FlowActiveStepDisplay _shown;
            private float _windowWidth, _contentWidth;
            private long _suiteSeconds = long.MinValue, _stepSeconds = long.MinValue;
            private bool _collapsed;

            internal ProgressPanel()
            {
                name = LabelName;
                pickingMode = PickingMode.Ignore;
                style.position = Position.Absolute;
                style.right = Margin;
                style.backgroundColor = new Color(.10f, .10f, .10f, .84f);
                style.flexDirection = FlexDirection.Row;
                _viewport.style.overflow = Overflow.Hidden;
                _viewport.style.flexShrink = 0;
                _content.style.paddingLeft = _content.style.paddingRight = Padding;
                _content.style.paddingTop = _content.style.paddingBottom = 3;
                _test.style.unityFontStyleAndWeight = FontStyle.Bold;
                _content.Add(TimedRow(_suite, _suiteTime));
                _content.Add(_test);
                _content.Add(TimedRow(_step, _stepTime));
                _viewport.Add(_content);
                Add(_viewport);

                _toggle = new Button(Toggle) { name = "upilot-flow-current-step-toggle", focusable = false };
                _toggle.style.width = ToggleWidth;
                _toggle.style.flexShrink = 0;
                _toggle.style.marginLeft = _toggle.style.marginRight = _toggle.style.marginTop = _toggle.style.marginBottom = 0;
                _toggle.style.paddingLeft = _toggle.style.paddingRight = 0;
                _toggle.style.fontSize = 16;
                Add(_toggle);
                UpdateToggle();
            }

            private static Label Row()
            {
                var label = new Label { pickingMode = PickingMode.Ignore, focusable = false, enableRichText = false };
                label.style.color = Color.white;
                label.style.marginLeft = label.style.marginRight = label.style.marginTop = label.style.marginBottom = 0;
                label.style.paddingLeft = label.style.paddingRight = 0;
                label.style.whiteSpace = WhiteSpace.NoWrap;
                label.style.overflow = Overflow.Hidden;
                return label;
            }

            private static Label Timer()
            {
                var label = Row();
                label.style.width = TimerWidth;
                label.style.flexShrink = 0;
                label.style.unityTextAlign = TextAnchor.MiddleRight;
                return label;
            }

            private static VisualElement TimedRow(Label title, Label timer)
            {
                var row = new VisualElement { pickingMode = PickingMode.Ignore };
                row.style.flexDirection = FlexDirection.Row;
                title.style.flexGrow = 1;
                title.style.flexShrink = 1;
                title.style.minWidth = 0;
                row.Add(title);
                row.Add(timer);
                return row;
            }

            internal void Hide()
            {
                if (style.display.value != DisplayStyle.None) style.display = DisplayStyle.None;
            }

            internal void Show(FlowActiveStepDisplay step, float windowWidth, long now)
            {
                if (style.display.value != DisplayStyle.Flex) style.display = DisplayStyle.Flex;
                // Measure text after the Editor panel's font has been applied.
                if ((_shown != step || _windowWidth != windowWidth) && !float.IsNaN(layout.width))
                {
                    LayoutContent(step, windowWidth);
                    _shown = step;
                    _windowWidth = windowWidth;
                }
                UpdateTime(_suiteTime, step.SuiteStartedAtUtcMs, now, ref _suiteSeconds);
                UpdateTime(_stepTime, step.StepStartedAtUtcMs, now, ref _stepSeconds);
            }

            private void LayoutContent(FlowActiveStepDisplay step, float windowWidth)
            {
                string suitePrefix = step.SuiteCount > 1 ? $"[套件] [{step.SuiteNumber}/{step.SuiteCount}]" : "[套件]";
                string testPrefix = $"[测试] [{step.TestNumber}/{step.TestCount}]";
                string stepPrefix = $"[步骤] [{step.StepNumber}]";
                string suite = SingleLine(step.SuiteTitle), test = SingleLine(step.TestTitle);
                if (test == suite) test = "";
                string stepTitle = SingleLine(step.StepTitle);
                float minWidth = MeasureContent(suitePrefix, testPrefix, stepPrefix);
                float desired = MeasureContent(Join(suitePrefix, suite), Join(testPrefix, test), Join(stepPrefix, stepTitle));
                float limit = Mathf.Min(windowWidth - 2 * Margin - ToggleWidth,
                    Mathf.Max(minWidth, windowWidth * .65f - ToggleWidth));
                _contentWidth = Mathf.Max(0, Mathf.Floor(Mathf.Min(limit, desired)));
                _content.style.width = _contentWidth;
                _viewport.style.width = _collapsed ? 0 : _contentWidth;

                float available = _contentWidth - 2 * Padding;
                SetRow(_suite, suitePrefix, suite, available - TimerWidth);
                SetRow(_test, testPrefix, test, available);
                SetRow(_step, stepPrefix, stepTitle, available - TimerWidth);
            }

            private float MeasureContent(string suite, string test, string step)
            {
                float timedWidth = Mathf.Max(Measure(_suite, suite), Measure(_step, step)) + TimerWidth;
                return Mathf.Ceil(Mathf.Max(timedWidth, Measure(_test, test))) + 2 * Padding;
            }

            private void Toggle()
            {
                _collapsed = !_collapsed;
                _viewport.style.transitionProperty = new List<StylePropertyName> { "width" };
                _viewport.style.transitionDuration = new List<TimeValue> { new(150, TimeUnit.Millisecond) };
                _viewport.style.width = _collapsed ? 0 : _contentWidth;
                UpdateToggle();
            }

            private void UpdateToggle()
            {
                _toggle.text = _collapsed ? "‹" : "›";
                _toggle.tooltip = _collapsed ? "展开 Flow 进度" : "收起 Flow 进度";
            }

            private static void UpdateTime(Label label, long startedAt, long now, ref long shownSeconds)
            {
                long seconds = startedAt > 0 ? Math.Max(0, now - startedAt) / 1000 : -1;
                if (seconds == shownSeconds) return;
                shownSeconds = seconds;
                label.text = FormatElapsed(seconds);
            }

            private static string Join(string prefix, string title) => title.Length == 0 ? prefix : prefix + " " + title;
            private static string SingleLine(string title) => title?.Replace('\r', ' ').Replace('\n', ' ').Trim() ?? "";
            private static float Measure(Label label, string text) => label.MeasureTextSize(text, 0, MeasureMode.Undefined, 0, MeasureMode.Undefined).x;

            private static void SetRow(Label label, string prefix, string title, float width) =>
                label.text = FitTitle(prefix, title, width, text => Measure(label, text));
        }

        internal static string FormatElapsed(long seconds)
        {
            if (seconds < 0) return "—";
            if (seconds < 3600) return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}", seconds / 60, seconds % 60);
            return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}", seconds / 3600, seconds / 60 % 60, seconds % 60);
        }

        // Measure whole strings with the row's actual font; keep text elements intact at the cut.
        internal static string FitTitle(string prefix, string title, float width, Func<string, float> measure)
        {
            if (title.Length == 0) return prefix;
            string start = prefix + " ", full = start + title;
            if (measure(full) <= width) return full;
            if (measure(start + "...") > width) return prefix;
            var boundaries = StringInfo.ParseCombiningCharacters(title);
            int low = 0, high = boundaries.Length - 1;
            while (low < high)
            {
                int mid = low + (high - low + 1) / 2;
                if (measure(start + title.Substring(0, boundaries[mid]) + "...") <= width) low = mid;
                else high = mid - 1;
            }
            return start + title.Substring(0, boundaries[low]) + "...";
        }

        private static void Clear()
        {
            foreach (var panel in Panels.Values) panel.RemoveFromHierarchy();
            Panels.Clear();
            ClosedWindows.Clear();
            s_step = null;
        }
    }
}
