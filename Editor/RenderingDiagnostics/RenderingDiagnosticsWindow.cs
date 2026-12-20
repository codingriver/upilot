// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Rendering
{
    public sealed class RenderingDiagnosticsWindow : EditorWindow
    {
        public static Func<string, string> Export;
        public static Func<string, string, RenderingEvidenceLink> Associate;
        private int _tab;
        private string _flowPlan = "", _associateSample = "", _selectedObjectKey, _acceptedScope = "", _acceptedCamera = "";
        private RenderingObjectIdentity _selectedIdentity;
        private readonly string[] _scopes = { "CurrentScene", "LoadedScenes", "SelectedRoot", "AssetFolder" };
        private int _scope, _kind, _sampleMode, _geometry, _count = 100, _rounds = 3, _warmup = 60, _sampleFrames = 300;
        private string _folder = "Assets", _scan, _sample, _overlay, _filter = "", _message = "", _details = "";
        private string _markers = "";
        private string _compareFirst = "", _compareSecond = "", _comparison = "";
        private RenderingMarkerCapability[] _availableMarkers = Array.Empty<RenderingMarkerCapability>();
        private GameObject _root;
        private Camera _camera;
        private SceneView _view;
        private RenderingPage _page;
        private Vector2 _scroll, _detailsScroll;
        private bool _includeInactive = true, _includeDisabled = true;
        [MenuItem("UPilot/Rendering Diagnostics", false, 105)]
        public static void OpenWindow() => GetWindow<RenderingDiagnosticsWindow>("Rendering Diagnostics");
        private void OnEnable() => EditorApplication.update += Observe;
        private void OnDisable()
        {
            EditorApplication.update -= Observe;
            if (!string.IsNullOrEmpty(_overlay)) Try(() => RenderingOverlayService.Stop(_overlay));
            // A window owns its overlay only. Closing it does not cancel shared scans or profiler experiments.
        }
        private void Observe() { if (!string.IsNullOrEmpty(_scan) || !string.IsNullOrEmpty(_sample)) Repaint(); }
        private void OnGUI()
        {
            var state = RenderingDiagnosticService.Observe();
            EditorGUILayout.LabelField("Rendering Diagnostics", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Read-only facts, conservative candidates, and explicit aggregate measurements are separate evidence. Frustum intersection does not establish actual visibility or occlusion.", MessageType.Info);
            if (!state.enabled) EditorGUILayout.HelpBox("Enable Rendering Diagnostics in UPilot's saved plugin preferences.", MessageType.Warning);
            EditorGUILayout.LabelField("Pipeline", RenderingFacts.Pipeline);
            EditorGUILayout.LabelField("Owner", state.ownerId + " " + state.status);
            if (_scan != null) EditorGUILayout.LabelField("Accepted scope / camera", _acceptedScope + " / " + _acceptedCamera);
            int tab = GUILayout.Toolbar(_tab, new[] { "Overview", "Mesh", "Batching", "Visibility", "Evidence & Samples" });
            if (tab != _tab) { _tab = tab; _page = null; _kind = tab == 1 ? 2 : tab == 3 ? 1 : 0; }
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            if (_tab == 0)
            {
            _scope = EditorGUILayout.Popup("Scope", _scope, _scopes);
            if (_scope == 2) _root = (GameObject)EditorGUILayout.ObjectField("Explicit root", _root, typeof(GameObject), true);
            if (_scope == 3) _folder = EditorGUILayout.TextField("Project asset folder", _folder);
            _camera = (Camera)EditorGUILayout.ObjectField("Optional camera", _camera, typeof(Camera), true);
            _includeInactive = EditorGUILayout.Toggle("Include inactive", _includeInactive);
            _includeDisabled = EditorGUILayout.Toggle("Include disabled", _includeDisabled);
            using (new EditorGUI.DisabledScope(!state.enabled || state.hasActiveWork))
                if (GUILayout.Button("Start read-only scan")) Try(Start);
            }
            if (!string.IsNullOrEmpty(_scan) && _tab != 4) DrawScan();
            if (_tab == 4)
            {
            DrawEvidence();
            EditorGUILayout.Space(); EditorGUILayout.LabelField("Isolated rendering sample", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("Requires explicit unpaused PlayMode. Creates its own scene, mesh, material, camera and render target. Existing project workloads are not disabled. Results are aggregate Editor measurements; observer effect remains unverified.", MessageType.None);
            _sampleMode = EditorGUILayout.Popup("Variant", _sampleMode, new[] { "baseline", "static", "instancing" });
            _geometry = EditorGUILayout.Popup("Geometry", _geometry, new[] { "triangle", "quad" });
            _count = EditorGUILayout.IntField("Instances (1–5000)", _count);
            _rounds = EditorGUILayout.IntField("Rounds (1–10)", _rounds);
            _warmup = EditorGUILayout.IntField("Warm-up frames", _warmup);
            _sampleFrames = EditorGUILayout.IntField("Capture frames", _sampleFrames);
            _markers = EditorGUILayout.TextField("Explicit marker names (semicolon)", _markers);
            if (GUILayout.Button("Generate reviewable Flow plan (does not execute)")) Try(() => _flowPlan = RenderingSamplePlan.Build(new RenderingSampleRequest { mode = new[] { "baseline", "static", "instancing" }[_sampleMode], geometry = _geometry == 0 ? "triangle" : "quad", instanceCount = _count, rounds = _rounds, warmupFrames = _warmup, sampleFrames = _sampleFrames, markerNames = _markers.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToArray() }));
            if (_flowPlan != "") { EditorGUILayout.TextArea(_flowPlan, GUILayout.Height(100)); if (GUILayout.Button("Copy this Flow plan JSON")) EditorGUIUtility.systemCopyBuffer = _flowPlan; }
            if (RenderingProfilerAccess.ListMarkers != null && GUILayout.Button("Discover available rendering markers (read only)")) Try(() => _availableMarkers = RenderingProfilerAccess.ListMarkers());
            if (_availableMarkers.Length > 0)
            {
                EditorGUILayout.LabelField("Available marker / unit (click to add)");
                foreach (var marker in _availableMarkers.Take(30)) if (GUILayout.Button(marker.name + " / " + marker.unit, EditorStyles.miniButton)) _markers = string.Join(";", _markers.Split(';').Append(marker.name).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct());
                if (_availableMarkers.Length > 30) EditorGUILayout.LabelField("Showing first 30; full bounded catalog is available through rendering.capabilities.");
            }
            using (new EditorGUI.DisabledScope(!state.enabled || state.hasActiveWork))
                if (GUILayout.Button("Start sample with existing profiler")) Try(() => {
                    var result = RenderingSampleService.Start(new RenderingSampleRequest { requestId = Guid.NewGuid().ToString("D"), mode = new[] { "baseline", "static", "instancing" }[_sampleMode], geometry = _geometry == 0 ? "triangle" : "quad", instanceCount = _count, rounds = _rounds, warmupFrames = _warmup, sampleFrames = _sampleFrames, markerNames = _markers.Split(';').Select(x => x.Trim()).Where(x => x.Length > 0).Distinct().ToArray() });
                    _sample = result.requestId; _associateSample = _sample;
                });
            if (!string.IsNullOrEmpty(_sample))
            {
                try { var sample = RenderingSampleService.Status(_sample); EditorGUILayout.LabelField("Sample", sample.status + " / round " + sample.round + " / frame " + sample.frame + " / cleanup " + sample.cleanup);
                    if (!sample.terminal && GUILayout.Button("Cancel original sample")) Try(() => RenderingSampleService.Cancel(_sample));
                    foreach (string path in sample.captureReports) EditorGUILayout.SelectableLabel(path, GUILayout.Height(20));
                    EditorGUILayout.LabelField("Selected", string.Join(", ", sample.selectedMarkers));
                    EditorGUILayout.LabelField("Unavailable (not zero)", string.Join(", ", sample.unavailableCounters));
                    EditorGUILayout.LabelField("Suppressed", string.Join(", ", sample.suppressedCounters));
                    if (sample.terminal) EditorGUILayout.HelpBox(sample.reason + "\nObserver effect: " + sample.observerEffect, MessageType.None);
                } catch (ArgumentException) { EditorGUILayout.LabelField("Sample receipt unavailable after domain change; execution was not replayed."); }
            }
            _compareFirst = EditorGUILayout.TextField("Compare first sample ID", _compareFirst);
            _compareSecond = EditorGUILayout.TextField("Compare second sample ID", _compareSecond);
            if (GUILayout.Button("Compare compatible aggregate measurements")) Try(() => _comparison = JsonUtility.ToJson(RenderingSampleComparison.Compare(new RenderingCompareRequest { firstRequestId = _compareFirst, secondRequestId = _compareSecond }), true));
            if (_comparison != "") EditorGUILayout.TextArea(_comparison, GUILayout.MaxHeight(150));
            }
            EditorGUILayout.EndScrollView();
            if (!string.IsNullOrEmpty(_message)) EditorGUILayout.HelpBox(_message, MessageType.Info);
        }
        private void Start()
        {
            var result = RenderingDiagnosticService.Start(new RenderingScanRequest { requestId = Guid.NewGuid().ToString("D"), scope = _scopes[_scope], folder = _folder,
                rootWireId = _root == null ? "" : RenderingFacts.WireId(_root), cameraWireId = _camera == null ? "" : RenderingFacts.WireId(_camera), domainId = RenderingFacts.DomainId,
                includeInactive = _includeInactive, includeDisabled = _includeDisabled });
            _scan = result.requestId; _page = null; _details = ""; _selectedIdentity = null; _selectedObjectKey = null;
            _acceptedScope = _scopes[_scope]; _acceptedCamera = _camera == null ? "not selected" : _camera.name + " [" + RenderingFacts.WireId(_camera) + "]";
        }
        private void DrawScan()
        {
            RenderingStatus status;
            try { status = RenderingDiagnosticService.Status(_scan); }
            catch (ArgumentException) { EditorGUILayout.HelpBox("Scan receipt evicted or domain changed; use the retained export or original MCP receipt.", MessageType.Warning); return; }
            EditorGUILayout.LabelField("Scan", status.status + " / " + status.processed + "/" + status.candidates + " / " + status.coverage + " / cleanup " + status.cleanup);
            EditorGUILayout.SelectableLabel(_scan, GUILayout.Height(18));
            if (!status.terminal) { if (GUILayout.Button("Cancel original scan")) Try(() => RenderingDiagnosticService.Cancel(_scan)); return; }
            int kind = EditorGUILayout.Popup("Result table", _kind, new[] { "findings", "renderers", "meshes" });
            string filter = EditorGUILayout.TextField("Text filter", _filter);
            if (kind != _kind || filter != _filter) { _kind = kind; _filter = filter; _page = null; }
            if (_page == null) Try(() => Query(0));
            if (_page != null)
            {
                EditorGUILayout.LabelField("Page", _page.offset + "–" + _page.nextOffset + " / " + _page.total);
                foreach (var finding in _page.findings) if (GUILayout.Button(finding.evidenceKind + " | " + finding.ruleId + " | " + finding.reason, EditorStyles.miniButton)) Select(finding.objectKey, finding);
                foreach (var renderer in _page.renderers) if (GUILayout.Button(renderer.identity.path + " | " + (renderer.candidateGroup ?? "no conservative instancing group"), EditorStyles.miniButton)) Select(renderer.identity.key, renderer);
                foreach (var mesh in _page.meshes) if (GUILayout.Button(mesh.identity.name + " | " + mesh.vertexCount + " vertices", EditorStyles.miniButton)) Select(mesh.identity.key, mesh);
                EditorGUILayout.BeginHorizontal();
                using (new EditorGUI.DisabledScope(_page.offset == 0)) if (GUILayout.Button("First page")) Try(() => Query(0));
                using (new EditorGUI.DisabledScope(!_page.hasMore)) if (GUILayout.Button("Next page")) Try(() => Query(_page.nextOffset));
                EditorGUILayout.EndHorizontal();
            }
            if (!string.IsNullOrEmpty(_details)) { _detailsScroll = EditorGUILayout.BeginScrollView(_detailsScroll, GUILayout.Height(180)); EditorGUILayout.TextArea(_details); EditorGUILayout.EndScrollView(); }
            bool prefabOccurrence = !string.IsNullOrEmpty(_selectedIdentity?.prefabAssetGuid);
            using (new EditorGUI.DisabledScope(_selectedIdentity == null)) if (GUILayout.Button(prefabOccurrence ? "Locate scanned prefab document" : "Locate selected result by original identity")) Try(() => {
                if (prefabOccurrence)
                {
                    var document = AssetDatabase.LoadAssetAtPath<GameObject>(AssetDatabase.GUIDToAssetPath(_selectedIdentity.prefabAssetGuid));
                    if (document == null) _message = "Scanned prefab document no longer resolves.";
                    else { EditorGUIUtility.PingObject(document); _message = "Located scanned prefab document. The captured renderer occurrence is historical; no child or base-source identity was substituted."; }
                    return;
                }
                var current = RenderingFacts.ResolveIdentity(_selectedIdentity); if (current == null) _message = "Stale identity: original object no longer resolves. No name or reused-ID fallback was used.";
                else { EditorGUIUtility.PingObject(current); _message = "Located original object: " + current.name; }
            });
            if (_tab != 3) return;
            var windows = SceneView.sceneViews.Cast<SceneView>().Where(x => x != null).ToArray();
            var labels = new[] { "Choose an explicit SceneView" }.Concat(windows.Select(x => x.titleContent.text + " [" + RenderingFacts.WireId(x) + "]")).ToArray();
            int selected = EditorGUILayout.Popup("Overlay window", Array.IndexOf(windows, _view) + 1, labels); _view = selected == 0 ? null : windows[selected - 1];
            using (new EditorGUI.DisabledScope(_view == null || RenderingDiagnosticService.Observe().hasActiveWork))
                if (GUILayout.Button("Show captured bounds for 60 seconds")) Try(() => { _overlay = RenderingOverlayService.Start(new RenderingOverlayRequest { requestId = Guid.NewGuid().ToString("D"), scanId = _scan, windowWireId = RenderingFacts.WireId(_view), domainId = RenderingFacts.DomainId, objectKey = _selectedObjectKey }).requestId; });
            if (GUILayout.Button("Clear selected-result overlay filter")) { _selectedObjectKey = null; _selectedIdentity = null; }
            if (!string.IsNullOrEmpty(_overlay) && GUILayout.Button("Release this window's overlay")) Try(() => { RenderingOverlayService.Stop(_overlay); _overlay = null; });
        }
        private void Select(string key, object value) { _selectedObjectKey = key; _selectedIdentity = RenderingDiagnosticService.ObjectIdentity(_scan, key); _details = JsonUtility.ToJson(value, true); }
        private void DrawEvidence()
        {
            EditorGUILayout.LabelField("Associate original measurement evidence", EditorStyles.boldLabel);
            _associateSample = EditorGUILayout.TextField("Completed sample ID", _associateSample);
            using (new EditorGUI.DisabledScope(Associate == null || string.IsNullOrEmpty(_scan) || RenderingDiagnosticService.Observe().hasActiveWork))
                if (GUILayout.Button("Associate sample's verified original captures")) Try(() => _message = JsonUtility.ToJson(Associate(_scan, _associateSample)));
            using (new EditorGUI.DisabledScope(Export == null || string.IsNullOrEmpty(_scan) || RenderingDiagnosticService.Observe().hasActiveWork))
                if (GUILayout.Button("Export frozen scan and associated measurements")) Try(() => _message = "Export receipt: " + Export(_scan));
        }
        private void Query(int offset) => _page = RenderingDiagnosticService.Results(new RenderingQuery { requestId = _scan, kind = new[] { "findings", "renderers", "meshes" }[_kind], text = _filter, offset = offset, limit = 50, expectedSnapshotId = offset == 0 ? null : _page?.snapshotId, queryKey = offset == 0 ? null : _page?.queryKey });
        private void Try(Action action) { try { action(); } catch (Exception error) { PackageDiagnostics.LogException("Rendering", error); _message = error.Message; } }
    }
}
