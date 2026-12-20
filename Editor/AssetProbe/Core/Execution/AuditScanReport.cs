using System;
using System.Collections.Generic;

namespace Codingriver.AssetProbe.Editor
{
    internal enum AuditScanFailureType
    {
        InvalidPrefab,
        PrefabLoadFailed,
        MissingNestedPrefab,
        PrefabScanIncomplete,
        PrefabUnloadFailed
    }

    [Serializable]
    internal sealed class AuditScanFailure
    {
        public string AssetPath;
        public string ObjectPath;
        public AuditScanFailureType FailureType;
        public string Reason;
        public string Detail;

        public AuditScanFailure Clone()
        {
            return (AuditScanFailure)MemberwiseClone();
        }
    }

    /// <summary>
    /// 记录一次审计中的资源扫描完整性；失败记录与业务审计结果保持分离。
    /// </summary>
    [Serializable]
    internal sealed class AuditScanReport
    {
        private enum CandidateState
        {
            Candidate,
            Success,
            Failed,
            Incomplete,
            Skipped
        }

        public int CandidateCount;
        public int LoadVerifiedCount;
        public int SuccessCount;
        public int FailedCount;
        public int IncompleteCount;
        public int SkippedCount;
        public List<AuditScanFailure> Failures = new List<AuditScanFailure>();

        [NonSerialized] private Dictionary<string, CandidateState> m_candidateStates;
        [NonSerialized] private HashSet<string> m_failureKeys;
        [NonSerialized] private HashSet<string> m_verifiedLoads;

        public int PendingCount => Math.Max(0, CandidateCount - SuccessCount - FailedCount - IncompleteCount - SkippedCount);
        public bool IsComplete => FailedCount == 0 && IncompleteCount == 0 && SkippedCount == 0 && PendingCount == 0;
        public void RegisterCandidate(string path)
        {
            EnsureRuntimeState();
            if (!m_candidateStates.ContainsKey(NormalizePath(path))) Transition(path, CandidateState.Candidate);
        }
        public void CompletePendingCandidates()
        {
            EnsureRuntimeState();
            foreach (var pair in new List<KeyValuePair<string, CandidateState>>(m_candidateStates))
                if (pair.Value == CandidateState.Candidate) Transition(pair.Key, CandidateState.Success);
        }

        public bool HasFailures => Failures != null && Failures.Count > 0;

        public void RegisterVerifiedLoad(string assetPath)
        {
            RegisterCandidate(assetPath);
            if (m_verifiedLoads == null) m_verifiedLoads = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (m_verifiedLoads.Add(NormalizePath(assetPath))) LoadVerifiedCount++;
        }

        public void RegisterSuccess(string assetPath)
        {
            Transition(assetPath, CandidateState.Success);
        }

        public void RegisterSkipped(string assetPath, string reason, string detail = null)
        {
            Transition(assetPath, CandidateState.Skipped);
            AddFailure(assetPath, string.Empty, AuditScanFailureType.InvalidPrefab, reason, detail);
        }

        public void RegisterLoadFailure(string assetPath, string reason, string detail = null)
        {
            Transition(assetPath, CandidateState.Failed);
            AddFailure(assetPath, string.Empty, AuditScanFailureType.PrefabLoadFailed, reason, detail);
        }

        public void RegisterIncomplete(string assetPath, string objectPath, string reason, string detail = null,
            AuditScanFailureType failureType = AuditScanFailureType.PrefabScanIncomplete)
        {
            Transition(assetPath, CandidateState.Incomplete);
            AddFailure(assetPath, objectPath, failureType, reason, detail);
        }

        public void RegisterUnloadFailure(string assetPath, string reason, string detail = null)
        {
            Transition(assetPath, CandidateState.Failed);
            AddFailure(assetPath, string.Empty, AuditScanFailureType.PrefabUnloadFailed, reason, detail);
        }

        public AuditScanReport Clone()
        {
            var clone = new AuditScanReport
            {
                CandidateCount = CandidateCount,
                LoadVerifiedCount = LoadVerifiedCount,
                SuccessCount = SuccessCount,
                FailedCount = FailedCount,
                IncompleteCount = IncompleteCount,
                SkippedCount = SkippedCount
            };

            if (Failures != null)
            {
                for (int i = 0; i < Failures.Count; i++)
                {
                    AuditScanFailure failure = Failures[i];
                    if (failure != null) clone.Failures.Add(failure.Clone());
                }
            }

            return clone;
        }

        private void Transition(string assetPath, CandidateState newState)
        {
            string key = NormalizePath(assetPath);
            EnsureRuntimeState();
            if (!m_candidateStates.TryGetValue(key, out CandidateState oldState))
            {
                oldState = CandidateState.Candidate;
                m_candidateStates.Add(key, oldState);
                CandidateCount++;
            }

            if (oldState == newState) return;
            Decrement(oldState);
            Increment(newState);
            m_candidateStates[key] = newState;
        }

        private void AddFailure(string assetPath, string objectPath, AuditScanFailureType failureType,
            string reason, string detail)
        {
            EnsureRuntimeState();
            string key = string.Join("|", new[]
            {
                NormalizePath(assetPath),
                objectPath ?? string.Empty,
                failureType.ToString(),
                reason ?? string.Empty
            });
            if (!m_failureKeys.Add(key)) return;

            Failures.Add(new AuditScanFailure
            {
                AssetPath = assetPath ?? string.Empty,
                ObjectPath = objectPath ?? string.Empty,
                FailureType = failureType,
                Reason = reason ?? string.Empty,
                Detail = detail ?? string.Empty
            });
        }

        private void EnsureRuntimeState()
        {
            if (m_candidateStates == null)
            {
                m_candidateStates = new Dictionary<string, CandidateState>(StringComparer.OrdinalIgnoreCase);
            }
            if (m_failureKeys == null)
            {
                m_failureKeys = new HashSet<string>(StringComparer.Ordinal);
                if (Failures == null)
                {
                    Failures = new List<AuditScanFailure>();
                }
                else
                {
                    for (int i = 0; i < Failures.Count; i++)
                    {
                        AuditScanFailure failure = Failures[i];
                        if (failure == null) continue;
                        m_failureKeys.Add(string.Join("|", new[]
                        {
                            NormalizePath(failure.AssetPath),
                            failure.ObjectPath ?? string.Empty,
                            failure.FailureType.ToString(),
                            failure.Reason ?? string.Empty
                        }));
                    }
                }
            }
        }

        private void Increment(CandidateState state)
        {
            switch (state)
            {
                case CandidateState.Success:
                    SuccessCount++;
                    break;
                case CandidateState.Failed:
                    FailedCount++;
                    break;
                case CandidateState.Incomplete:
                    IncompleteCount++;
                    break;
                case CandidateState.Skipped:
                    SkippedCount++;
                    break;
            }
        }

        private void Decrement(CandidateState state)
        {
            switch (state)
            {
                case CandidateState.Success:
                    SuccessCount = Math.Max(0, SuccessCount - 1);
                    break;
                case CandidateState.Failed:
                    FailedCount = Math.Max(0, FailedCount - 1);
                    break;
                case CandidateState.Incomplete:
                    IncompleteCount = Math.Max(0, IncompleteCount - 1);
                    break;
                case CandidateState.Skipped:
                    SkippedCount = Math.Max(0, SkippedCount - 1);
                    break;
            }
        }

        private static string NormalizePath(string assetPath)
        {
            return (assetPath ?? string.Empty).Replace('\\', '/').Trim();
        }
    }
}
