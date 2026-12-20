using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Owned or borrowed Capture identity. Borrowed sessions can never be stopped here.</summary>
    public sealed class FlowEvidenceSession
    {
        private readonly string _ownerToken;
        public string SessionId { get; }
        public bool OwnsCapture => _ownerToken != null;
        private FlowEvidenceSession(string sessionId, string ownerToken)
        { SessionId = sessionId; _ownerToken = ownerToken; }
        public static FlowEvidenceSession Borrow(string sessionId)
        {
            var result = UPilotConsoleCaptureApi.Status(sessionId);
            if (!result.ok || result.session?.sessionId != sessionId || (!result.session.active && !SealedByRunner(result.session)))
                throw new InvalidOperationException("STEP_CAPTURE_IDENTITY_INVALID");
            return new FlowEvidenceSession(sessionId, null);
        }
        public static FlowEvidenceSession StartOwned(ConsoleCaptureStartPayload request)
        {
            if (request == null || string.IsNullOrEmpty(request.ownerToken))
                throw new ArgumentException("An explicit owner token is required.");
            var result = UPilotConsoleCaptureApi.Start(request);
            if (!result.ok || result.session == null) throw new InvalidOperationException(result.error);
            return new FlowEvidenceSession(result.session.sessionId, request.ownerToken);
        }
        public long Boundary()
        {
            var result = UPilotConsoleCaptureApi.GetBoundary(SessionId);
            if (!result.ok)
            {
                var manifest = UPilotConsoleCaptureApi.Status(SessionId).session;
                if (manifest?.sessionId == SessionId && SealedByRunner(manifest)) return manifest.nextSequence;
                throw new InvalidOperationException(result.errorCode + ": " + result.errorMessage);
            }
            return result.nextSequence;
        }
        // The text writer may still be flushing. Intake and the last sequence are already frozen;
        // only the original release/verify phases may declare artifact verification complete.
        private static bool SealedByRunner(ConsoleCaptureManifest m) => m.ManuallyPreempted && !m.active;
        public ConsoleCaptureResult StopOwned()
        {
            if (!OwnsCapture) throw new InvalidOperationException("STEP_CAPTURE_NOT_OWNED");
            return UPilotConsoleCaptureApi.Stop(SessionId, _ownerToken);
        }
        public static void AddInterval(List<FlowLogInterval> intervals, string phase, string instanceId, long from, long to)
        {
            if (from < 0 || to < from) throw new ArgumentException("Invalid interval.");
            if (to == from) return;
            intervals.Add(new FlowLogInterval
            { phaseId = phase, caseId = instanceId, fromSequenceInclusive = from, toSequenceExclusive = to });
        }
    }
}
