// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.MemoryExplorer
{
    /// <summary>Task/lease entry point; the retained upstream windows provide the detailed visualizers.</summary>
    public sealed class MemoryExplorerDashboard : EditorWindow
    {
        private readonly string _owner = "gui:" + Guid.NewGuid().ToString("D");
        private readonly List<MemoryTaskStatus> _loaded = new List<MemoryTaskStatus>();
        private string _task = "", _filter = "", _cursor = "", _error = "";
        private int _selected, _view;
        private MemoryPage _page;
        private MemoryTaskStatus _preparedA, _preparedB;
        private Vector2 _scroll;
        private readonly string[] _views = { "overview", "native", "managed", "types", "nativeTypes", "delegates", "delegateTargets", "gcHandles", "staticFields", "heaps" };
        private void OnEnable() { MemoryPluginRuntime.Completed += Completed; EditorApplication.update += Repaint; minSize = new Vector2(720, 400); }
        private void OnDisable()
        {
            MemoryPluginRuntime.Completed -= Completed; EditorApplication.update -= Repaint;
            foreach (var item in _loaded) { try { MemoryPluginRuntime.Close(item.snapshotId, item.leaseId, _owner); } catch (Exception ex) { PackageDiagnostics.LogException("MemoryExplorer", ex); } }
            MemoryPluginRuntime.ReleaseOwner(_owner);
        }
        private void Completed(MemoryTaskStatus status)
        {
            if (status.taskId != _task) return;
            if (status.kind == "prepare" && status.status == "completed")
            {
                string owner = "gui:view:" + Guid.NewGuid().ToString("D");
                var window = CreateInstance<HeapExplorerWindow>();
                window.AttachSnapshot(MemoryPluginRuntime.Snapshot(_preparedA.snapshotId, _preparedA.leaseId, _owner), _preparedA.sourcePath,
                    _preparedA.snapshotId, MemoryPluginRuntime.Acquire(_preparedA.snapshotId, owner), owner);
                if (_preparedB != null) window.AttachComparison(MemoryPluginRuntime.Snapshot(_preparedB.snapshotId, _preparedB.leaseId, _owner), _preparedB.sourcePath,
                    _preparedB.snapshotId, MemoryPluginRuntime.Acquire(_preparedB.snapshotId, owner), owner);
                window.Show(); _preparedA = _preparedB = null;
            }
            if (!string.IsNullOrEmpty(status.snapshotId)) { _loaded.Add(status); _selected = _loaded.Count - 1; }
            if (status.resultCount > 0) { _cursor = ""; _page = MemoryPluginRuntime.Results(status.taskId, _owner, "", 100); }
        }
        private MemoryRequest Request(string kind)
        {
            var result = new MemoryRequest { requestId = Guid.NewGuid().ToString("D"), kind = kind, view = _views[_view], filter = _filter };
            if (_loaded.Count > 0) { result.snapshotId = _loaded[_selected].snapshotId; result.leaseId = _loaded[_selected].leaseId; }
            return result;
        }
        private void Run(MemoryRequest request)
        {
            try { _error = ""; _task = MemoryPluginRuntime.Start(request, _owner).taskId; }
            catch (Exception ex) { _error = ex.Message; PackageDiagnostics.LogException("MemoryExplorer", ex); }
        }
        public void Import(string path) { var r = Request("import"); r.path = path; Run(r); }
        private void OnGUI()
        {
            var cap = MemoryPluginRuntime.Capabilities();
            EditorGUILayout.HelpBox("Legacy .heap analysis retains all object/type/delegate/root/property/hex views. Results have partial reference coverage; duplicate groups are candidates, not reclaimable memory. Raw-format capture compatibility: " + cap.captureVerification, MessageType.Info);
            if (!cap.enabled) { EditorGUILayout.HelpBox("Enable Memory Explorer in UPilot plugin settings, then save.", MessageType.Warning); return; }
            using (new EditorGUILayout.HorizontalScope()) using (new EditorGUI.DisabledScope(!cap.callableNow))
            {
                if (GUILayout.Button("Import snapshot")) { var path = EditorUtility.OpenFilePanel("Import snapshot", "", ""); if (path.Length > 0) Import(path); }
                using (new EditorGUI.DisabledScope(!cap.canCapture)) if (GUILayout.Button("Capture selected Editor")) { var r = Request("capture"); r.target = "Editor"; Run(r); }
            }
            EditorGUILayout.LabelField("Availability", cap.reason.Length == 0 ? "Ready for a new task" : cap.reason);
            if (_error.Length > 0) EditorGUILayout.HelpBox(_error, MessageType.Error);
            if (_task.Length > 0)
            {
                var status = MemoryPluginRuntime.Status(_task);
                EditorGUILayout.LabelField(status.kind + " / " + status.status, status.elapsedSeconds.ToString("F1") + " / " + status.timeoutSeconds + " s; cleanup=" + status.cleanup);
                if (status.error.Length > 0) EditorGUILayout.HelpBox(status.error, MessageType.Error);
                if (!status.terminal && GUILayout.Button("Request cancellation")) MemoryPluginRuntime.Cancel(_task, _owner);
                if (status.artifactPath.Length > 0) EditorGUILayout.SelectableLabel(status.artifactPath, GUILayout.Height(20));
            }
            if (_loaded.Count == 0) return;
            _selected = EditorGUILayout.Popup("Snapshot", _selected, _loaded.ConvertAll(x => x.sourcePath + " [" + x.snapshotId.Substring(0, 8) + "]").ToArray());
            var selected = _loaded[_selected];
            EditorGUILayout.SelectableLabel("SHA256 " + selected.sourceHash, GUILayout.Height(20));
            using (new EditorGUILayout.HorizontalScope())
            {
                using (new EditorGUI.DisabledScope(!cap.callableNow)) if (GUILayout.Button("Prepare full analysis views"))
                {
                    _preparedA = selected; _preparedB = null; Run(Request("prepare"));
                }
                using (new EditorGUI.DisabledScope(!cap.callableNow || _loaded.Count != 2))
                    if (GUILayout.Button("Compare A/B")) { var r = Request("compare"); var b = _loaded[1 - _selected]; r.snapshotBId = b.snapshotId; r.leaseBId = b.leaseId; Run(r); }
                using (new EditorGUI.DisabledScope(!cap.callableNow || _loaded.Count != 2))
                    if (GUILayout.Button("Full A/B view")) { _preparedA = selected; _preparedB = _loaded[1 - _selected]; var r = Request("prepare"); r.snapshotBId = _preparedB.snapshotId; r.leaseBId = _preparedB.leaseId; Run(r); }
                if (GUILayout.Button("Close lease")) { MemoryPluginRuntime.Close(selected.snapshotId, selected.leaseId, _owner); _loaded.RemoveAt(_selected); _selected = 0; return; }
            }
            _view = EditorGUILayout.Popup("View", _view, _views); _filter = EditorGUILayout.TextField("Search", _filter);
            using (new EditorGUILayout.HorizontalScope()) using (new EditorGUI.DisabledScope(!cap.callableNow))
            {
                if (GUILayout.Button("Query")) Run(Request("query"));
                if (GUILayout.Button("Duplicates")) Run(Request("duplicates"));
                if (GUILayout.Button("Export CSV")) { var path = EditorUtility.SaveFilePanel("Export CSV", "", "memory", "csv"); if (path.Length > 0) { var r = Request("export"); r.outputPath = path; Run(r); } }
                if (GUILayout.Button("Save legacy heap")) { var path = EditorUtility.SaveFilePanel("Save legacy heap", "", "memory", "heap"); if (path.Length > 0) { var r = Request("export"); r.outputPath = path; r.format = "heap"; Run(r); } }
            }
            if (_page == null) return;
            EditorGUILayout.LabelField("Rows", _page.totalCount + "; coverage=" + _page.coverage);
            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            foreach (var row in _page.items)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.SelectableLabel((row.key ?? "") + "  " + (row.name ?? row.type ?? row.address ?? "") + "  " + (row.size ?? "") + "  " + (row.evidence ?? ""), GUILayout.Height(24));
                    if (row.key != null && (row.key.StartsWith("1:") || row.key.StartsWith("2:") || row.key.StartsWith("3:") || row.key.StartsWith("4:")))
                        using (new EditorGUI.DisabledScope(!cap.callableNow)) if (GUILayout.Button("Roots", GUILayout.Width(60))) { var r = Request("roots"); r.objectKey = row.key; Run(r); }
                }
            }
            EditorGUILayout.EndScrollView();
            if (_page.nextCursor.Length > 0 && GUILayout.Button("Next page")) { _cursor = _page.nextCursor; _page = MemoryPluginRuntime.Results(_page.queryId, _owner, _cursor, 100); }
        }
    }
}
