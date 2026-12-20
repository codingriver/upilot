#if UNITY_EDITOR && UPILOT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    public sealed class FastCaptureFlowWindow : EditorWindow
    {
        private void OnGUI()
        {
            EditorGUI.DrawRect(new Rect(0, 0, position.width, position.height), Color.green);
            GUILayout.Label("FastCapture Flow acceptance");
        }
    }
    /// <summary>Explicit Case-owned test fixture: open once, close in Finally. No Step callbacks are invoked here.</summary>
    [FlowStep("acceptance.fast_capture_flow_fixture", Subtitle = "截图用例夹具")]
    public sealed class FastCaptureFlowFixtureStep : FlowObjectStepBase
    {
        private sealed class Owned
        {
            internal FlowFixtureScope Scope;
            internal Camera Camera;
            internal FlowPreviewScene Preview;
            internal FastCaptureFlowWindow Window, Duplicate;
            internal string Directory, Occupied;
            internal CancellationTokenSource Cancel;
            internal TaskCompletionSource<bool> Gate;
            internal Task<FastCaptureResult> Held;
            internal bool GateStarted;
        }
        private static readonly Dictionary<string, Owned> Cases = new();
        private Task<byte[][]> _read;
        private string[] _paths;
        private int _expected;
        private Owned _owned;
        private string _action;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("action", required: true)
            .StringArray("paths").Integer("expected", 1);
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema()
            .ObjectArray("targets", new FlowArgumentSchema().String("Kind").String("InstanceId").String("DomainGeneration").String("FullTypeName").Integer("Width").Integer("Height")
                .StringArray("Channels").Boolean("DepthPreview"), 1, 16)
            .String("directory").String("occupied").Boolean("verified");
        private static void Check(bool c, string message) { if (!c) throw new InvalidOperationException("FASTCAPTURE_FLOW_FIXTURE: " + message); }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            _action = context.Arguments.String("action");
            if (_action == "open")
            {
                Check(!Cases.ContainsKey(phase.RunId) && !FastCapture.IsBusy, "fixture or capture already active");
                _owned = new Owned { Scope = FlowFixtureScope.OpenLocal(),
                    Directory = Path.GetFullPath(Path.Combine(Application.dataPath, "..", "Logs/UPilot/FastCaptureFlow", Guid.NewGuid().ToString("N"))) };
                Cases.Add(phase.RunId, _owned); // before acquisition, so Finally can recover partial setup
                var preview = _owned.Preview = FlowPreviewScene.Open(_owned.Scope);
                _owned.Camera = preview.CreateRoot("FastCapture Flow Camera").AddComponent<Camera>();
                _owned.Camera.enabled = false; _owned.Camera.clearFlags = CameraClearFlags.SolidColor;
                _owned.Camera.backgroundColor = Color.red; _owned.Camera.cullingMask = 0;
                _owned.Scope.Defer("window", () => { if (_owned.Window != null) _owned.Window.Close(); }, () => _owned.Window == null);
                _owned.Window = ScriptableObject.CreateInstance<FastCaptureFlowWindow>();
                _owned.Window.titleContent = new GUIContent("FastCapture Flow");
                _owned.Window.position = new Rect(120, 120, 320, 180); _owned.Window.ShowUtility();
                Directory.CreateDirectory(_owned.Directory); _owned.Occupied = Path.Combine(_owned.Directory, "occupied.png");
                File.WriteAllText(_owned.Occupied, "do-not-overwrite");
            }
            else if (!Cases.TryGetValue(phase.RunId, out _owned))
            {
                if (_action == "close") { Succeed(); return; }
                throw new InvalidOperationException("Original fixture missing");
            }
            if (_action == "open" || _action == "color" || _action == "depth" || _action == "multi-depth" || _action == "partial")
            {
                var cameras = new List<Camera> { _owned.Camera };
                if (_action == "multi-depth")
                    for (int i = 2; i <= 3; i++)
                    {
                        var camera = _owned.Preview.CreateRoot("Flow Camera " + i).AddComponent<Camera>();
                        camera.enabled = false; camera.clearFlags = CameraClearFlags.SolidColor; camera.cullingMask = 0;
                        camera.backgroundColor = i == 2 ? Color.green : Color.blue; cameras.Add(camera);
                    }
                bool depth = _action == "depth" || _action == "multi-depth";
                var targets = cameras.Select(camera => FlowPlanBuilder.Object(
                    ("Kind", "camera"), ("InstanceId", UPilotEntityIds.ToWireId(camera).ToString()),
                    ("Width", 96), ("Height", 64), ("Channels", depth ? new[] { "color", "rawDepth", "linearDepth" } : new[] { "color" }),
                    ("DepthPreview", depth))).ToList();
                if (_action == "partial") targets.Add(FlowPlanBuilder.Object(("Kind", "camera"), ("InstanceId", "2147483000"),
                    ("Width", 96), ("Height", 64), ("Channels", new[] { "color" }), ("DepthPreview", false)));
                OutputJson(phase, "targets", FlowPlanBuilder.Json(targets));
                Output(phase, "directory", _owned.Directory); Output(phase, "occupied", _owned.Occupied); Succeed();
            }
            else if (_action == "window")
            {
                OutputJson(phase, "targets", FlowPlanBuilder.Json(new[] { FlowPlanBuilder.Object(
                    ("Kind", "editorWindow"), ("InstanceId", UPilotEntityIds.ToWireId(_owned.Window).ToString()),
                    ("DomainGeneration", UPilotWindowDiagnostics.DomainReloadEpoch.ToString()),
                    ("FullTypeName", _owned.Window.GetType().FullName)) }));
                Succeed();
            }
            else if (_action == "verify")
            {
                _paths = context.Arguments.Property("paths").Items.Select(v => v.String()).ToArray();
                _expected = (int)context.Arguments.Integer("expected", 1);
                Check(_paths.Length == _expected && !FastCapture.IsBusy, "explicit Step did not wait for save/release");
                var paths = _paths;
                _read = Task.Run(() => paths.Select(File.ReadAllBytes).ToArray());
            }
            else if (_action == "duplicate")
            {
                _owned.Scope.Defer("duplicate", () => { if (_owned.Duplicate != null) _owned.Duplicate.Close(); }, () => _owned.Duplicate == null);
                _owned.Duplicate = ScriptableObject.CreateInstance<FastCaptureFlowWindow>(); _owned.Duplicate.ShowUtility(); Succeed();
            }
            else if (_action == "unduplicate") { _owned.Duplicate.Close(); _owned.Duplicate = null; Succeed(); }
            else if (_action == "hold")
            {
                _owned.Cancel = new CancellationTokenSource();
                _owned.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var owned = _owned;
                FastCapture.BeforeCaptureForTests = async () => {
                    var token = owned.Cancel.Token;
                    using var registration = token.Register(() => owned.Gate.TrySetCanceled(token));
                    owned.GateStarted = true; await owned.Gate.Task;
                };
                _owned.Held = FastCapture.CaptureAndSaveAsync(new FastCaptureRequest {
                    OutputFilePath = Path.Combine(_owned.Directory, "held.png"),
                    Targets = new[] { new FastCaptureTarget { InstanceId = UPilotEntityIds.ToWireId(_owned.Camera).ToString(), Width = 96, Height = 64 } },
                    ExecutionConstraints = new FastCaptureExecutionConstraints { DeadlineUtcMs = phase.DeadlineUtcMs }
                }, out _, _owned.Cancel.Token);
            }
            else if (_action == "release" || _action == "close") _owned.Cancel?.Cancel();
            else if (_action == "fail") Fail("FASTCAPTURE_EXPECTED_FAILURE", "Intentional business failure; no normal end screenshot.");
            else throw new ArgumentException(_action);
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (_action == "hold")
            {
                if (!_owned.GateStarted) return;
                Check(!_owned.Held.IsCompleted && FastCapture.IsBusy, "real asynchronous capture must be suspended"); Succeed(); return;
            }
            if (_action == "release" || _action == "close")
            {
                if (_owned.Held != null && !_owned.Held.IsCompleted) return;
                if (_owned.Held != null)
                {
                    var result = _owned.Held.GetAwaiter().GetResult();
                    Check(result.Cleanup.ResourcesReleased && result.Code == FastCaptureResultCode.Cancelled, "held task cancellation/release");
                    FastCapture.BeforeCaptureForTests = null; _owned.Cancel.Dispose(); _owned.Cancel = null; _owned.Held = null;
                }
                if (FastCapture.IsBusy) return;
                if (_action == "close")
                {
                    Check(File.ReadAllText(_owned.Occupied) == "do-not-overwrite", "occupied path was overwritten");
                    _owned.Scope.Dispose(); Cases.Remove(phase.RunId);
                    Check(_owned.Camera == null && _owned.Window == null && _owned.Duplicate == null, "owned objects leaked");
                }
                Succeed(); return;
            }
            if (_action != "verify" || !_read.IsCompleted) return;
            var bytes = _read.GetAwaiter().GetResult();
            for (int i = 0; i < bytes.Length; i++)
            {
                Check(bytes[i].Length > 8, "empty output");
                if (_paths[i].EndsWith(".png", StringComparison.OrdinalIgnoreCase))
                {
                    var image = new Texture2D(1, 1);
                    try { Check(ImageConversion.LoadImage(image, bytes[i]), "PNG decode"); Check(image.width > 0 && image.height > 0, "PNG size"); }
                    finally { UnityEngine.Object.DestroyImmediate(image); }
                }
                else Check(BitConverter.ToUInt32(bytes[i], 0) == 20000630, "EXR magic");
            }
            Output(phase, "verified", true); Succeed();
        }
    }
}
#endif
