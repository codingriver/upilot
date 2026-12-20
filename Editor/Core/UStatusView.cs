// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot
{
    /// <summary>Presentation of one frozen Unity snapshot. No service or operation admission.</summary>
    public sealed class UStatusView
    {
        public int Version => 3;
        public UStatus UnityStatus { get; }
        public long UnitySequence { get; }
        public long UnityObservedAt { get; }
        public bool UnityObservationFresh { get; }
        public bool HasCompileFailure { get; }
        public string Summary => UStatusService.Describe(UnityStatus);

        internal UStatusView(UStatusSnapshot snapshot, long now)
        {
            UnityObservationFresh = UStatusService.IsFresh(snapshot, now);
            UnityStatus = UnityObservationFresh ? snapshot.status : UStatus.Unknown;
            UnitySequence = snapshot?.sequence ?? 0;
            UnityObservedAt = snapshot?.observedAt ?? 0;
            HasCompileFailure = UnityObservationFresh && snapshot.scriptCompilationFailed;
        }
    }
}
