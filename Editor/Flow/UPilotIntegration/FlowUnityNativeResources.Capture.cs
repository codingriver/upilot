using System;
using System.IO;
using System.Linq;
using System.Text;
using UnityEditor;

namespace CodingRiver.UPilot.Flow
{
    internal sealed partial class FlowUnityNativeResources
    {
        // Only this Editor's cleanup locator crosses Reload/reset. Never put the stop token in
        // SessionState, reports or logs; use the credential already frozen before native dispatch.
        [Serializable] private sealed class CaptureLocator { public string path, owner, key, session; }
        private static string LocatorKey(string root, string editor) => "UPilot.Flow.CaptureRelease/" + Path.GetFullPath(root).TrimEnd('/', '\\') + "/" + editor;
        private string CaptureKey => LocatorKey(_projectRoot, _editorIdentity);
        internal static bool HasServiceCaptureIntent => !string.IsNullOrEmpty(SessionState.GetString(
            LocatorKey(UPilotProjectConfig.ProjectRoot, FlowEditorRunStore.EditorIdentity), ""));
        internal static void ReleaseServiceCaptureIntent() => new FlowUnityNativeResources(null,
            UPilotProjectConfig.ProjectRoot, FlowEditorRunStore.EditorIdentity).ReleaseHardResetResources();
        internal static void ForgetVerifiedRunnerStop(ConsoleCaptureManifest session)
        {
            if (session?.ManuallyPreempted != true || session.active || session.finishedAtUtcMs <= 0) return;
            var resources = new FlowUnityNativeResources(null, UPilotProjectConfig.ProjectRoot, FlowEditorRunStore.EditorIdentity);
            var prior = resources.ReadCaptureIntent();
            if (prior == null || prior.key != session.requestKey || prior.owner != session.ownerId
                || !string.IsNullOrEmpty(prior.session) && prior.session != session.sessionId) return;
            var credential = resources.ReadReleaseCredential(prior.path, prior.owner, prior.key, FlowExecutionService.RequireMainThread);
            if (MatchesCapture(credential, session)) SessionState.EraseString(resources.CaptureKey);
        }
        private CaptureLocator ReadCaptureIntent()
        {
            string json = SessionState.GetString(CaptureKey, "");
            return json.Length == 0 ? null : Decode<CaptureLocator>(json);
        }
        private void RecordCaptureIntent(Facts facts)
        {
            string json = Encode(new CaptureLocator { path = facts.credentialPath, owner = facts.runId, key = facts.requestKey, session = facts.sessionId });
            SessionState.SetString(CaptureKey, json);
            if (SessionState.GetString(CaptureKey, "") != json) throw new InvalidDataException("FLOW_CAPTURE_INTENT_UNVERIFIED");
        }
        private void ForgetCaptureIntent(Facts facts)
        {
            var prior = ReadCaptureIntent();
            if (prior?.path == facts.credentialPath && prior.owner == facts.runId && prior.key == facts.requestKey)
                SessionState.EraseString(CaptureKey);
        }
        private FlowNativeResourceObservation RegisterCaptureIntent(Facts facts)
        {
            var prior = ReadCaptureIntent();
            if (prior != null)
            {
                // Never replace a pending release (including a lost Start acknowledgement).
                var current = UPilotConsoleCaptureApi.Status(null).session;
                if (current?.active == true && current.requestKey != facts.requestKey)
                    return OccupiedCapture(facts, current, "已有日志采集会话正在运行");
                throw new InvalidDataException("FLOW_CAPTURE_PREVIOUS_RELEASE_UNVERIFIED");
            }
            RecordCaptureIntent(facts); return null;
        }
        private static FlowNativeResourceObservation OccupiedCapture(Facts facts, ConsoleCaptureManifest other, string detail)
        {
            // Verified here means there is no resource to release, NOT that Capture succeeded.
            facts.terminal = facts.verified = true;
            string owner = other.ownerId ?? "";
            if (owner.Length > 128) owner = owner.Substring(0, 128);
            return Result(facts, "FLOW_CAPTURE_OCCUPIED", new InvalidOperationException(
                "FLOW_CAPTURE_OCCUPIED: " + detail + "; session=" + other.sessionId + "; owner=" + owner));
        }
        private static bool MatchesCapture(Credential c, ConsoleCaptureManifest m) => c != null && m != null
            && c.runId == m.ownerId && c.requestKey == m.requestKey && !string.IsNullOrEmpty(c.ownerToken)
            && string.Equals(m.ownerTokenSha256, Digest(Encoding.UTF8.GetBytes(c.ownerToken)), StringComparison.OrdinalIgnoreCase);
        private async System.Threading.Tasks.Task<FlowNativeResourceObservation> ReleaseFlowTextAsync(FlowCommittedResourcePhase phase, Action guard, Action workerGuard)
        {
            guard(); FlowExecutionService.RequireMainThread(); var f=Decode<Facts>(phase.OwnedFactsJson); Identity(phase.Resource,f);
            if (!_credentials.TryGetValue(f.credentialPath, out var c))
            {
                if (workerGuard == null) throw new InvalidDataException("FLOW_CAPTURE_ORIGINAL_WORKER_REQUIRED");
                c = await System.Threading.Tasks.Task.Run(() => ReadReleaseCredential(f.credentialPath, f.runId, f.requestKey, workerGuard)); guard();
            }
            var m=UPilotConsoleCaptureApi.Status(f.sessionId).session;
            if (!MatchesCapture(c,m) || !string.IsNullOrEmpty(f.sessionId) && f.sessionId != m.sessionId) throw new InvalidDataException("FLOW_CAPTURE_OWNER_UNVERIFIED");
            f.sessionId=m.sessionId; f.acquired=true; f.releaseDispatched=true; f.nativeErrorCode=f.nativeErrorType=f.nativeErrorStack="";
            if (m.active || m.finishedAtUtcMs == 0) { var stopped=await UPilotConsoleCaptureService.AwaitFlowStop(UPilotConsoleCaptureApi.Stop(m.sessionId,c.ownerToken)); guard(); if (stopped?.ok != true) throw new InvalidDataException("FLOW_CAPTURE_STOP_UNVERIFIED: " + stopped?.error); }
            guard(); f.released=true; ForgetCaptureIntent(f); return Result(f);
        }
        private static void StopExactCapture(string session, Credential c)
        {
            var result = UPilotConsoleCaptureApi.Stop(session, c.ownerToken);
            if (result?.ok != true) throw new InvalidDataException("FLOW_CAPTURE_STOP_UNVERIFIED: " + result?.error);
            var read = UPilotConsoleCaptureApi.Status(session);
            if (!read.ok || read.session?.sessionId != session || !MatchesCapture(c, read.session)
                || read.session.active || read.session.finishedAtUtcMs <= 0)
                throw new InvalidDataException("FLOW_CAPTURE_STOP_UNVERIFIED: " + session);
        }
        private Credential ReadReleaseCredential(string reference, string owner, string key, Action guard)
        {
            string path = SafePath(reference);
            RejectReparseParents(path);
            var c = Decode<Credential>(new UTF8Encoding(false, true).GetString(ReadBounded(path, 16384, guard)));
            if (c == null || c.credentialPath != reference || c.editorIdentity != _editorIdentity || c.runId != owner || c.requestKey != key)
                throw new InvalidDataException("FLOW_CAPTURE_RELEASE_UNVERIFIED: original credential mismatch");
            return c;
        }
        private Credential FindLegacyCaptureCredential(ConsoleCaptureManifest m)
        {
            // An explicit hard reset may encounter a pre-locator run. Search only original Flow
            // credential slots in this service lifetime, never paths supplied by the active capture.
            string lifetimeHash = Digest(Encoding.UTF8.GetBytes(UPilotServiceLifetime.Id));
            var lifetimes = new[] {
                Path.Combine(_projectRoot, UPilotOutputPaths.FlowState, "lifetimes", lifetimeHash),
                Path.Combine(_projectRoot, UPilotOutputPaths.LegacyFlowState, "Flow", "lifetimes", lifetimeHash)
            };
            string name = UPilotOutputPaths.Files.FlowCheckpoint + ".capture." + m.ownerId + ".credential";
            Credential At(string directory)
            {
                var path = Path.GetFullPath(Path.Combine(directory, name)); RejectReparseParents(path);
                if (!File.Exists(path)) return null;
                var c = ReadReleaseCredential(path, m.ownerId, m.requestKey, FlowExecutionService.RequireMainThread);
                return MatchesCapture(c, m) ? c : null;
            }
            int inspected = 0;
            foreach (string lifetime in lifetimes)
            {
                var first = At(lifetime);
                if (first != null) return first;
                var resets = Path.Combine(lifetime, "resets"); RejectReparseParents(Path.Combine(resets, name));
                if (!Directory.Exists(resets)) continue;
                foreach (var generation in Directory.EnumerateDirectories(resets))
                {
                    if (++inspected > 64) break;
                    if (!Guid.TryParseExact(Path.GetFileName(generation), "N", out _)) continue;
                    var c = At(generation); if (c != null) return c;
                }
            }
            return null;
        }
        // Hard reset revokes execution synchronously; relinquishing this exact file writer can finish later.
        private bool ReleaseForReset(ConsoleCaptureManifest m, Credential c)
        {
            if (m.artifactLayoutVersion != 4) { StopExactCapture(m.sessionId,c); return true; }
            var pending=UPilotConsoleCaptureService.AwaitFlowStop(UPilotConsoleCaptureApi.Stop(m.sessionId,c.ownerToken));
            if (pending.IsCompleted) { VerifyResetStop(pending.GetAwaiter().GetResult(),m,c); return true; }
            _=FinishResetRelease(pending,m,c,FlowStepDiagnostics.Capture()); return false;
        }
        private static void VerifyResetStop(ConsoleCaptureResult result, ConsoleCaptureManifest original, Credential c)
        {
            if (result?.ok != true || result.session?.sessionId != original.sessionId || !MatchesCapture(c,result.session) || result.session.active || result.session.finishedAtUtcMs <= 0)
                throw new InvalidDataException("FLOW_CAPTURE_STOP_UNVERIFIED: " + original.sessionId);
        }
        private async System.Threading.Tasks.Task FinishResetRelease(System.Threading.Tasks.Task<ConsoleCaptureResult> pending, ConsoleCaptureManifest m, Credential c,
            FlowStepDiagnostics diagnostics)
        {
            try { VerifyResetStop(await pending,m,c); var prior=ReadCaptureIntent();
                if (prior?.owner==m.ownerId && prior.key==m.requestKey && (string.IsNullOrEmpty(prior.session) || prior.session==m.sessionId)) SessionState.EraseString(CaptureKey); }
            catch (Exception e) { diagnostics.Exception(e); }
        }
        private void ReleaseCapturedLease()
        {
            var prior = ReadCaptureIntent();
            var status = UPilotConsoleCaptureApi.Status(prior?.session);
            var m = status.session;
            if (prior == null)
            {
                if (m?.active != true) return;
                var cached = _credentials.Values.FirstOrDefault(c => c.editorIdentity == _editorIdentity && MatchesCapture(c, m));
                if (cached != null) { ReleaseForReset(m,cached); return; }
                // Pre-upgrade sessions have no locator. A Flow-looking name is diagnostic, never authority.
                if (Guid.TryParseExact(m.ownerId, "N", out _) && m.requestKey == "flow:" + m.ownerId + ":" + m.ownerId + "/resource/Capture/case")
                {
                    var legacy = FindLegacyCaptureCredential(m);
                    if (legacy == null) throw new InvalidDataException("FLOW_CAPTURE_OWNER_UNVERIFIED: " + m.sessionId);
                    RecordCaptureIntent(new Facts { runId = legacy.runId, requestKey = legacy.requestKey, credentialPath = legacy.credentialPath, sessionId = m.sessionId });
                    if (ReleaseForReset(m,legacy)) SessionState.EraseString(CaptureKey);
                }
                return; // External or borrowed capture: leave it running.
            }
            if (!status.ok || m == null || string.IsNullOrEmpty(m.sessionId) || prior.owner != m.ownerId || prior.key != m.requestKey
                || !string.IsNullOrEmpty(prior.session) && prior.session != m.sessionId)
                throw new InvalidDataException("FLOW_CAPTURE_RELEASE_UNVERIFIED: original session not confirmed");
            var c = ReadReleaseCredential(prior.path, prior.owner, prior.key, FlowExecutionService.RequireMainThread);
            if (!MatchesCapture(c, m))
                throw new InvalidDataException("FLOW_CAPTURE_RELEASE_UNVERIFIED: original credential mismatch");
            if (m.active || m.artifactLayoutVersion == 4 && m.finishedAtUtcMs <= 0) { if (!ReleaseForReset(m,c)) return; }
            else if (m.finishedAtUtcMs <= 0) throw new InvalidDataException("FLOW_CAPTURE_STOP_UNVERIFIED: " + m.sessionId);
            SessionState.EraseString(CaptureKey);
        }
    }
}
