// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace CodingRiver.UPilot.Rendering
{
    [InitializeOnLoad]
    public static class RenderingOverlayService
    {
        private sealed class Lease
        {
            internal RenderingOverlayRequest request;
            internal RenderingOverlayStatus status;
            internal string fingerprint;
            internal SceneView window;
            internal List<RenderingRendererFact> renderers;
            internal readonly Stopwatch clock = new();
            internal Action ownerGuard;
            internal Action releaseGuard;
            internal PackageOperationFailures failures;
            internal bool ownerRevoked;
        }
        private static readonly Dictionary<string, Lease> Leases = new(StringComparer.Ordinal);
        public static bool HasActive => Leases.Values.Any(x => !x.status.terminal || x.status.cleanup == "unverified");
        public static string ActiveId => Leases.Values.FirstOrDefault(x => !x.status.terminal || x.status.cleanup == "unverified")?.request.requestId;
        static RenderingOverlayService()
        {
            EditorApplication.update += Tick;
            AssemblyReloadEvents.beforeAssemblyReload += () => StopAll("domain_reload");
            EditorApplication.quitting += () => StopAll("editor_quit");
        }
        public static RenderingOverlayStatus Start(RenderingOverlayRequest request) => Start(request, null);
        public static RenderingOverlayStatus Start(RenderingOverlayRequest request, PackageOperationFailures failures)
        {
            RenderingDiagnosticService.RequireMainThread(); RenderingDiagnosticService.RequireId(request?.requestId);
            if (request.schemaVersion != 1) throw new ArgumentException("Unsupported schemaVersion.");
            if (request.domainId != RenderingFacts.DomainId) throw new ArgumentException("Overlay requires the current Editor domain for its transient SceneView identity.");
            string fingerprint = RenderingDiagnosticService.Fingerprint(request);
            if (Leases.TryGetValue(request.requestId, out var old))
            { if (fingerprint != old.fingerprint) throw new InvalidOperationException("RENDERING_REQUEST_CONFLICT"); return Status(request.requestId); }
            RenderingDiagnosticService.RequireAvailable(request.authorization);
            if (request.timeoutSeconds < 5 || request.timeoutSeconds > 300) throw new ArgumentOutOfRangeException(nameof(request.timeoutSeconds));
            if (Leases.Count >= 128) throw new InvalidOperationException("RENDERING_OVERLAY_HISTORY_FULL");
            var window = Resources.FindObjectsOfTypeAll<SceneView>().FirstOrDefault(x => RenderingFacts.WireId(x) == request.windowWireId);
            if (window == null) throw new ArgumentException("Explicit SceneView window identity is stale.");
            var snapshot = RenderingDiagnosticService.Snapshot(request.scanId);
            if (snapshot.domainId != RenderingFacts.DomainId) throw new InvalidOperationException("RENDERING_STALE_SNAPSHOT");
            var renderers = snapshot.renderers.Where(x => string.IsNullOrEmpty(request.objectKey) || x.identity.key == request.objectKey).Take(1001).ToList();
            if (renderers.Count > 1000) throw new ArgumentException("Overlay supports at most 1000 bounds; select a narrower result.");
            var lease = new Lease { request = RenderingDiagnosticService.Clone(request), fingerprint = fingerprint, window = window, renderers = renderers,
                status = new RenderingOverlayStatus { requestId = request.requestId, scanId = request.scanId, windowWireId = request.windowWireId, status = "active", cleanup = "pending", timeoutSeconds = request.timeoutSeconds, drawnBounds = renderers.Count } };
            lease.ownerGuard = RenderingDiagnosticService.CaptureOwner?.Invoke(request.authorization);
            lease.failures = failures;
            lease.releaseGuard = RenderingDiagnosticService.CaptureRelease?.Invoke(request.authorization);
            Leases.Add(request.requestId, lease); lease.clock.Start();
            SceneView.duringSceneGui -= Draw; SceneView.duringSceneGui += Draw;
            window.Repaint(); return Status(request.requestId);
        }
        private static void Draw(SceneView view)
        {
            if (Event.current.type != EventType.Repaint) return;
            foreach (var lease in Leases.Values.Where(x => !x.status.terminal && !x.ownerRevoked && x.window == view))
            {
                var color = Handles.color; var matrix = Handles.matrix; var z = Handles.zTest;
                try
                {
                    Handles.matrix = Matrix4x4.identity;
                    Handles.zTest = UnityEngine.Rendering.CompareFunction.Always;
                    foreach (var fact in lease.renderers)
                    {
                        Handles.color = fact.visibilityReasons.Contains("outsideFrustum") ? new Color(1, .5f, .2f) : new Color(.2f, 1, .6f);
                        Handles.DrawWireCube(fact.worldBounds.center, fact.worldBounds.size);
                    }
                    var camera = lease.renderers.FirstOrDefault(x => x.camera != null)?.camera;
                    if (camera != null) DrawFrustum(camera.culling);
                    Handles.BeginGUI();
                    try { GUI.Label(new Rect(12, 12, 580, 36), "UPilot: captured bounds / geometric intersections only (not live visibility)", EditorStyles.helpBox); }
                    finally { Handles.EndGUI(); }
                }
                catch (Exception error) { PackageDiagnostics.OperationFailure("Rendering", error, lease.failures); Release(lease, "draw_failed"); }
                finally { Handles.color = color; Handles.matrix = matrix; Handles.zTest = z; }
            }
        }
        private static void DrawFrustum(Matrix4x4 culling)
        {
            if (Mathf.Abs(culling.determinant) < 1e-12f) return;
            var inverse = culling.inverse; var points = new Vector3[8];
            for (int i = 0; i < 8; i++) points[i] = inverse.MultiplyPoint(new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
            Handles.color = Color.cyan;
            for (int i = 0; i < 8; i++) foreach (int bit in new[] { 1, 2, 4 }) if ((i & bit) == 0) Handles.DrawLine(points[i], points[i | bit]);
        }
        private static void Tick()
        {
            foreach (var lease in Leases.Values)
            {
                if (lease.ownerRevoked)
                {
                    if (!lease.status.terminal && lease.clock.Elapsed.TotalSeconds >= lease.request.timeoutSeconds)
                    {
                        lease.status.terminal = true; lease.status.cleanup = "unverified"; lease.status.status = "interrupted";
                        lease.status.reason = "Original Flow cleanup authorization was not received before the lease deadline.";
                        string message = "[UPilot Rendering] Overlay " + lease.request.requestId + ": " + lease.status.reason;
                        if (lease.failures != null) lease.failures.RecordTerminalError(message, independentFailure: true);
                        else PackageDiagnostics.Log("Rendering", LogType.Error, message);
                    }
                    continue;
                }
                if (!lease.status.terminal) try { lease.ownerGuard?.Invoke(); } catch (Exception error) { PackageDiagnostics.OperationFailure("Rendering", error, lease.failures); Release(lease, "owner_revoked"); }
                if (!lease.status.terminal && (lease.window == null || RenderingFacts.WireId(lease.window) != lease.request.windowWireId || lease.clock.Elapsed.TotalSeconds >= lease.request.timeoutSeconds))
                    Release(lease, lease.window == null ? "window_closed" : "lease_expired");
            }
        }
        public static RenderingOverlayStatus Status(string id)
        {
            RenderingDiagnosticService.RequireMainThread(); var lease = Get(id); var status = RenderingDiagnosticService.Clone(lease.status);
            if (!status.terminal) status.elapsedSeconds = lease.clock.Elapsed.TotalSeconds; return status;
        }
        public static RenderingOverlayStatus Stop(string id)
        { RenderingDiagnosticService.RequireMainThread(); var lease = Get(id); Release(lease, "stopped"); return Status(id); }
        public static RenderingOverlayStatus CleanupFlow(string id, Action originalCleanupGuard)
        {
            RenderingDiagnosticService.RequireMainThread(); var lease = Get(id);
            if (lease.request.authorization == null || originalCleanupGuard == null) throw new ArgumentException("Original Flow cleanup authorization required.");
            originalCleanupGuard(); Release(lease, "original Flow cleanup", originalCleanupGuard); return Status(id);
        }
        public static void StopAll(string reason)
        { RenderingDiagnosticService.RequireMainThread(); foreach (var lease in Leases.Values) if (!lease.status.terminal) Release(lease, reason); }
        private static Lease Get(string id) => Leases.TryGetValue(id, out var lease) ? lease : throw new ArgumentException("Unknown overlay lease.");
        private static void Release(Lease lease, string reason, Action originalCleanupGuard = null)
        {
            if (lease.status.terminal) return;
            Action release = originalCleanupGuard ?? lease.releaseGuard ?? lease.ownerGuard;
            if (lease.request.authorization != null)
            {
                try { release?.Invoke(); }
                catch { lease.ownerRevoked = true; lease.status.status = "awaitingOwnerCleanup"; lease.status.reason = reason; return; }
            }
            bool last = Leases.Values.All(x => x == lease || x.status.terminal && x.status.cleanup == "verified");
            if (last) { release?.Invoke(); SceneView.duringSceneGui -= Draw; }
            lease.status.status = "released"; lease.status.cleanup = "verified"; lease.status.terminal = true;
            lease.status.reason = reason; lease.status.elapsedSeconds = lease.clock.Elapsed.TotalSeconds;
            lease.renderers.Clear(); if (lease.window != null) lease.window.Repaint(); lease.window = null;
        }
    }
}
