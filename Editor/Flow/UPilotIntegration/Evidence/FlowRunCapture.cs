using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Private credentials and write-ahead ownership for the executor's one Capture.</summary>
    internal sealed class FlowRunCapture
    {
        [Serializable] private sealed class Ownership
        {
            public string runId, editorIdentity, ownerToken, sessionId = "";
            public bool startIntent, stopIntent;
            public long stopRequestedAt;
        }
        private readonly string _path;
        private readonly Ownership _ownership;
        internal string SessionId => _ownership.sessionId;
        internal FlowRunCapture(string path, string runId, bool restore)
        {
            _path = path;
            if (restore)
            {
                _ownership = JsonUtility.FromJson<Ownership>(File.ReadAllText(path));
                if (_ownership == null || _ownership.runId != runId
                    || _ownership.editorIdentity != FlowEditorRunStore.EditorIdentity
                    || string.IsNullOrEmpty(_ownership.ownerToken) || !_ownership.startIntent
                    || _ownership.stopIntent && _ownership.stopRequestedAt <= 0)
                    throw new InvalidDataException("STEP_CAPTURE_OWNERSHIP_INVALID");
            }
            else _ownership = new Ownership
            {
                runId = runId, editorIdentity = FlowEditorRunStore.EditorIdentity,
                ownerToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")
            };
        }
        private void Save() => FlowEditorRunStore.SaveJson(_path, JsonUtility.ToJson(_ownership));
        internal void Start()
        {
            if (_ownership.startIntent) throw new InvalidOperationException("STEP_CAPTURE_START_NOT_REPLAYABLE");
            _ownership.startIntent = true;
            Save();
            var result = UPilotConsoleCaptureApi.Start(new ConsoleCaptureStartPayload
            {
                title = "Step plan " + _ownership.runId, ownerId = _ownership.runId,
                ownerToken = _ownership.ownerToken, requestKey = "step-plan:" + _ownership.runId
            }, "Flow");
            if (!result.ok || result.session == null
                || result.session.ownerId != _ownership.runId
                || result.session.requestKey != "step-plan:" + _ownership.runId)
                throw new InvalidOperationException("STEP_CAPTURE_START_UNCONFIRMED");
            _ownership.sessionId = result.session.sessionId;
            Save();
        }
        internal ConsoleCaptureManifest Observe()
        {
            if (string.IsNullOrEmpty(SessionId)) throw new InvalidDataException("STEP_CAPTURE_START_UNCONFIRMED");
            var result = UPilotConsoleCaptureApi.Status(SessionId);
            using var hash = SHA256.Create();
            string expected = string.Concat(hash.ComputeHash(Encoding.UTF8.GetBytes(_ownership.ownerToken)).Select(b => b.ToString("x2")));
            if (!result.ok || result.session == null || result.session.sessionId != SessionId
                || result.session.ownerId != _ownership.runId
                || result.session.requestKey != "step-plan:" + _ownership.runId
                || !string.Equals(result.session.ownerTokenSha256, expected, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("STEP_CAPTURE_IDENTITY_INVALID");
            return result.session;
        }
        internal bool StopAndVerify(long now, out ConsoleCaptureManifest manifest,
            out FlowReportArtifact[] artifacts, Action<FlowReportArtifact[]> register = null,
            Func<bool> withinDeadline = null)
        {
            manifest = null; artifacts = Array.Empty<FlowReportArtifact>();
            if (!_ownership.stopIntent)
            {
                Observe();
                if (withinDeadline != null && !withinDeadline()) return false;
                _ownership.stopIntent = true; _ownership.stopRequestedAt = now;
                Save();
                if (withinDeadline != null && !withinDeadline()) return false;
                // A lost response never authorizes a second Stop. Subsequent ticks only inspect files.
                try { UPilotConsoleCaptureApi.Stop(SessionId, _ownership.ownerToken); }
                catch { /* Confirm the persisted identity below, without repeating Stop. */ }
            }
            try
            {
                manifest = Observe();
                artifacts = VerifyStopped(manifest, register);
                return true;
            }
            catch when (now - _ownership.stopRequestedAt < 10000) { return false; }
        }
        internal static FlowReportArtifact[] VerifyStopped(ConsoleCaptureManifest manifest,
            Action<FlowReportArtifact[]> register = null)
            => UPilotCaptureFileVerifier.VerifyStoppedFiles(manifest, JsonUtility.ToJson(manifest),
                Path.GetFullPath(Path.Combine(Application.dataPath, "..")), register, CancellationToken.None);


    }
}
