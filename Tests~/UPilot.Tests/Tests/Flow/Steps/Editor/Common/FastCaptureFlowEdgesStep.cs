#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    // Test-owned fixtures and passive gates only. Flow remains the only executor.
    [FlowStep("acceptance.fast_capture_flow_edges", Subtitle = "截图边界验收")]
    public sealed class FastCaptureFlowEdgesStep : FlowObjectStepBase
    {
        private sealed class Owned
        {
            internal FlowFixtureScope Scope;
            internal string Directory, RunId;
            internal TaskCompletionSource<bool> Gate;
            internal bool Started, Released, CancelObserved;
            internal int Calls;
            internal double StopAt;
            internal EditorApplication.CallbackFunction Observe;
            internal ulong TooltipId;
            internal Type TooltipType;
        }
        [Serializable] private sealed class Envelope { public FlowStepRun domain; }
        private static readonly Dictionary<string, Owned> Cases = new();
        private static readonly string Domain = Guid.NewGuid().ToString("N");
        private Owned _owned;
        private string _action;
        private Task<byte[][]> _read;
        private string[] _paths;
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("action", required: true)
            .String("target", "sceneView").StringArray("paths").Integer("expected", 1)
            .Object("attachment", new FlowArgumentSchema().StringArray("outputPaths", required: true)
                .String("operationId", required: true).String("instanceId").String("status").Boolean("saved"));
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema()
            .ObjectArray("targets", new FlowArgumentSchema().String("Kind").String("InstanceId")
                .String("DomainGeneration").String("FullTypeName").Integer("Width").Integer("Height"), 1, 16)
            .String("directory").String("gateEvidence").Boolean("verified");
        private static void Require(bool condition, string message)
        { if (!condition) throw new InvalidOperationException("FASTCAPTURE_FLOW_EDGES: " + message); }
        private static FlowStepRun State(string run) => JsonUtility.FromJson<Envelope>(FlowExecutionService.StateJson(run)).domain;
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            _action = context.Arguments.String("action");
            string reloadKey = "UPilot.FastCapture.Flow.Reload." + phase.RunId;
            if (_action == "reload-arm")
            {
                Require(!FastCapture.IsBusy && FastCapture.BeforeCaptureForTests == null, "foreign capture before reload");
                SessionState.SetString(reloadKey + ".domain", Domain);
                SessionState.SetInt(reloadKey + ".calls", 0);
                FastCapture.BeforeCaptureForTests = () => {
                    SessionState.SetInt(reloadKey + ".calls", SessionState.GetInt(reloadKey + ".calls", 0) + 1);
                    var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    Require(FastCapture.IsBusy && !gate.Task.IsCompleted, "reload capture must really suspend");
                    SessionState.SetBool(reloadKey + ".suspended", true);
                    return gate.Task; // Core's beforeAssemblyReload interrupt must release the reservation.
                };
                Succeed(); return;
            }
            if (_action == "reload-verify")
            {
                Require(SessionState.GetString(reloadKey + ".domain", "") != Domain
                    && SessionState.GetBool(reloadKey + ".suspended", false)
                    && SessionState.GetInt(reloadKey + ".calls", 0) == 1 && !FastCapture.IsBusy,
                    "reload happened, one original suspended submission, no replay and release required");
                var state = State(phase.RunId);
                var starts = state.steps.SelectMany(s => Newtonsoft.Json.Linq.JArray.Parse(s.optionalScreenshotsJson))
                    .Where(a => (string)a["boundary"] == "start").ToArray();
                Require(starts.Length == 1, "one original start receipt across reload");
                Require(starts[0]["outputPaths"].Any() && starts[0]["outputPaths"].All(p => !File.Exists((string)p)),
                    "interrupted start reservation must be removed, not replayed");
                Output(phase, "gateEvidence", "domainChanged=true; suspended=true; submissions=1; busy=false; originalStartFiles=0");
                Succeed(); return;
            }
            if (_action == "open")
            {
                Require(!Cases.ContainsKey(phase.RunId) && !FastCapture.IsBusy, "owned fixture/capture already active");
                _owned = new Owned { RunId = phase.RunId, Scope = FlowFixtureScope.OpenLocal(),
                    Directory = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs/UPilot/FastCaptureEdges", Guid.NewGuid().ToString("N"))) };
                Cases.Add(phase.RunId, _owned);
                Output(phase, "directory", _owned.Directory);
                string kind = context.Arguments.String("target", "sceneView");
                UnityEngine.Object target = null;
                if (kind == "sceneView")
                {
                    var views = Resources.FindObjectsOfTypeAll<SceneView>();
                    Require(views.Length <= 1, "sceneView positive fixture requires zero/one existing view");
                    if (views.Length == 1) target = views[0];
                    else
                    {
                        var scene = ScriptableObject.CreateInstance<SceneView>(); target = scene;
                        _owned.Scope.Defer("sceneView", () => { if (scene != null) scene.Close(); }, () => scene == null);
                        scene.ShowUtility();
                    }
                    ((SceneView)target).Repaint();
                }
                else if (kind == "gameView")
                {
                    Require(EditorApplication.isPlaying, "GameView fixture requires explicit PlayMode Step");
                    var root = new GameObject("FastCapture owned GameView camera");
                    _owned.Scope.Defer("game camera", () => { if (root != null) UnityEngine.Object.DestroyImmediate(root); }, () => root == null);
                    var camera = root.AddComponent<Camera>(); camera.depth = 10000;
                    camera.clearFlags = CameraClearFlags.SolidColor; camera.backgroundColor = Color.blue; camera.cullingMask = 0;
                    var gameType = typeof(EditorWindow).Assembly.GetType("UnityEditor.GameView", true);
                    var windows = Resources.FindObjectsOfTypeAll(gameType).Cast<EditorWindow>().ToArray();
                    Require(windows.Length <= 1, "GameView fixture does not guess among multiple windows");
                    var game = windows.Length == 1 ? windows[0] : (EditorWindow)ScriptableObject.CreateInstance(gameType);
                    if (windows.Length == 0)
                    {
                        _owned.Scope.Defer("gameView", () => { if (game != null) game.Close(); }, () => game == null);
                        game.ShowUtility();
                    }
                    game.Focus(); game.Repaint(); // Explicit test preparation; never part of automatic capture.
                }
                else if (kind == "camera")
                {
                    var preview = FlowPreviewScene.Open(_owned.Scope);
                    var camera = preview.CreateRoot("FastCapture gate camera").AddComponent<Camera>();
                    camera.enabled = false; camera.clearFlags = CameraClearFlags.SolidColor; camera.cullingMask = 0;
                    target = camera;
                }
                else if (kind == "tooltip")
                {
                    var type = typeof(EditorWindow).Assembly.GetType("UnityEditor.TooltipView", true);
                    Require(!FastCaptureWindows.ListNativeTooltips().Any(), "refuse to replace an existing native tooltip");
                    var show = type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                        .SingleOrDefault(m => m.Name == "Show" && m.GetParameters().Length == 3
                            && m.GetParameters()[0].ParameterType == typeof(string) && m.GetParameters()[1].ParameterType == typeof(Rect));
                    Require(show != null, "unsupported tooltip Show signature: " + string.Join(";", type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Where(m => m.Name == "Show").Select(m => m.ToString())));
                    var parent = ScriptableObject.CreateInstance<FastCaptureFlowWindow>();
                    _owned.Scope.Defer("tooltip parent", () => { if (parent != null) parent.Close(); }, () => parent == null);
                    parent.position = new Rect(200, 200, 320, 180); parent.ShowUtility();
                    var guiView = typeof(EditorWindow).GetField("m_Parent", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(parent);
                    Require(guiView != null && show.GetParameters()[2].ParameterType.IsInstanceOfType(guiView), "tooltip parent GUIView");
                    show.Invoke(null, new object[] { "FastCapture owned native tooltip", new Rect(300, 300, 180, 30), guiView });
                    var tips = FastCaptureWindows.ListNativeTooltips().ToArray(); Require(tips.Length == 1, "native tooltip was not created uniquely");
                    target = Resources.FindObjectsOfTypeAll(type).Single(t => UPilotEntityIds.ToWireId(t) == tips[0].instanceId);
                    var original = target;
                    var originalId = tips[0].instanceId;
                    _owned.TooltipId = originalId; _owned.TooltipType = type;
                    _owned.Scope.Defer("tooltip", () => {
                        var live = FastCaptureWindows.ListNativeTooltips().ToArray();
                        Require(live.All(t => t.instanceId == originalId), "tooltip owner changed; refuse global close");
                        if (live.Length != 0) type.GetMethod("Close", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Invoke(null, null);
                    }, () => !FastCaptureWindows.ListNativeTooltips().Any(t => t.instanceId == originalId));
                }
                else throw new ArgumentException(kind);
                var args = FlowPlanBuilder.Object(("Kind", kind), ("Width", 160), ("Height", 90));
                if (target != null)
                {
                    args["InstanceId"] = UPilotEntityIds.ToWireId(target).ToString();
                    args["DomainGeneration"] = UPilotWindowDiagnostics.DomainReloadEpoch.ToString();
                    args["FullTypeName"] = target.GetType().FullName;
                }
                OutputJson(phase, "targets", FlowPlanBuilder.Json(new[] { args })); Succeed(); return;
            }
            if (_action == "fixture-target")
            {
                var w = FlowStepServices.Current.ResolveReadyFlowUiHost(phase.RunId, phase.InstanceId, phase.ContextJson);
                Require(w != null, "ready fixture host missing");
                OutputJson(phase, "targets", FlowPlanBuilder.Json(new[] { FlowPlanBuilder.Object(("Kind", "editorWindow"),
                    ("InstanceId", UPilotEntityIds.ToWireId(w).ToString()), ("DomainGeneration", UPilotWindowDiagnostics.DomainReloadEpoch.ToString()), ("FullTypeName", w.GetType().FullName)) }));
                Succeed(); return;
            }
            if (_action == "verify" || _action == "verify-attachment")
            {
                var paths = context.Arguments.Property("paths");
                if (_action == "verify-attachment")
                {
                    var attachment = context.Arguments.Property("attachment");
                    Require(attachment?.Property("operationId")?.String() == FlowStepServices.Current.CallbackOperationId,
                        "screenshot receipt must belong to the current operation");
                    paths = attachment.Property("outputPaths");
                }
                _paths = paths.Items.Select(p => p.String()).ToArray();
                Require(_paths.Length == context.Arguments.Integer("expected", 1), "capture file count");
                if (_action == "verify") Require(!FastCapture.IsBusy, "explicit capture incomplete");
                return;
            }
            if (!Cases.TryGetValue(phase.RunId, out _owned))
            { if (_action == "close") { Succeed(); return; } throw new InvalidOperationException("owned fixture missing"); }
            if (_action == "arm")
            {
                Require(FastCapture.BeforeCaptureForTests == null && !FastCapture.IsBusy, "foreign test gate");
                var owned = _owned;
                owned.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                owned.StopAt = EditorApplication.timeSinceStartup + 60;
                FastCapture.BeforeCaptureForTests = () => {
                    owned.Calls++; owned.Started = true;
                    Require(FastCapture.IsBusy && !owned.Gate.Task.IsCompleted, "production capture did not suspend");
                    var state = State(owned.RunId);
                    Require(!state.cancelRequested && state.steps[state.cursor].stage == "Executing", "cancellation preceded real suspension");
                    return owned.Gate.Task;
                };
                // Passive observer: release only the injected gate once the original executor cancels/times out.
                owned.Observe = () => {
                    if (!owned.Started) return;
                    var state = State(owned.RunId);
                    bool ended = state.cancelRequested || state.terminal || state.steps[state.cursor].stage == "Cleaning";
                    if (!ended && EditorApplication.timeSinceStartup < owned.StopAt) return;
                    owned.CancelObserved = ended; owned.Released = true;
                    EditorApplication.update -= owned.Observe; owned.Gate.TrySetResult(true);
                };
                EditorApplication.update += owned.Observe;
                _owned.Scope.Defer("capture test gate", () => {
                    EditorApplication.update -= owned.Observe; owned.Gate.TrySetResult(true); FastCapture.BeforeCaptureForTests = null;
                }, () => owned.Gate.Task.IsCompleted && FastCapture.BeforeCaptureForTests == null);
                Succeed();
            }
            else if (_action == "verify-gate")
            {
                Require(_owned.Started && _owned.Released && _owned.CancelObserved && _owned.Calls == 1 && !FastCapture.IsBusy,
                    "original gate suspension/cancel/release/count not verified");
                Require(!Directory.Exists(_owned.Directory) || Directory.GetFiles(_owned.Directory).Length == 0, "canceled capture retained reserved/partial file");
                Output(phase, "gateEvidence", "started=true; incomplete=true; originalTerminationObserved=true; calls=1; busy=false; files=0");
                Output(phase, "verified", true); Succeed();
            }
            else if (_action == "close")
            {
                Require(!FastCapture.IsBusy, "capture still owns resources");
                if (_owned.TooltipId != 0)
                {
                    var live = FastCaptureWindows.ListNativeTooltips().ToArray();
                    Require(live.All(t => t.instanceId == _owned.TooltipId), "tooltip owner changed before close");
                    if (live.Length != 0) _owned.TooltipType.GetMethod("Close", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Invoke(null, null);
                    return; // Unity closes the native Tooltip window on a subsequent Editor update.
                }
                _owned.Scope.Dispose(); Cases.Remove(phase.RunId); Succeed();
            }
            else throw new ArgumentException(_action);
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (_action == "close" && _owned != null && _owned.TooltipId != 0)
            {
                if (FastCaptureWindows.ListNativeTooltips().Any(t => t.instanceId == _owned.TooltipId)) return;
                _owned.Scope.Dispose(); Cases.Remove(phase.RunId); Succeed(); return;
            }
            if (_action != "verify" && _action != "verify-attachment") return;
            if (_read == null)
            {
                if (FastCapture.IsBusy) return;
                var paths = _paths;
                _read = Task.Run(() => paths.Select(File.ReadAllBytes).ToArray());
                return;
            }
            if (!_read.IsCompleted) return;
            foreach (var bytes in _read.GetAwaiter().GetResult())
            {
                var image = new Texture2D(1, 1);
                try { Require(ImageConversion.LoadImage(image, bytes) && image.width > 0 && image.height > 0, "PNG decode"); }
                finally { UnityEngine.Object.DestroyImmediate(image); }
            }
            Output(phase, "verified", true); Succeed();
        }
    }
}
#endif
