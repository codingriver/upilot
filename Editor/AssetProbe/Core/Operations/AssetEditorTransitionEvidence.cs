using System;
using System.Collections;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>Read-only projection of existing Editor/compile authorities, never a lifecycle writer.</summary>
    public sealed class AssetEditorTransitionEvidence
    {
        public readonly bool Fresh, StableEditMode, IsUpdating, IsCompiling, PendingReload, ScriptCompilationFailed;
        public readonly long Sequence;
        public readonly int DomainGeneration, ErrorCount;
        public readonly string ProducerEpoch, CompileCycleId, CompileEvidenceCycleId, CompileOperationId, CompileFailure;
        public readonly bool CompileTerminal, ErrorsVerified, EvidencePersisted;
        public AssetEditorTransitionEvidence(bool fresh, long sequence, int domainGeneration, string producerEpoch,
            bool stableEditMode, bool isUpdating, bool isCompiling, bool pendingReload, bool scriptCompilationFailed,
            string compileCycleId, string compileEvidenceCycleId, string compileOperationId,
            bool compileTerminal, bool errorsVerified, bool evidencePersisted, int errorCount, string compileFailure)
        {
            Fresh = fresh; Sequence = sequence; DomainGeneration = domainGeneration; ProducerEpoch = producerEpoch;
            StableEditMode = stableEditMode; IsUpdating = isUpdating; IsCompiling = isCompiling; PendingReload = pendingReload; ScriptCompilationFailed = scriptCompilationFailed;
            CompileCycleId = compileCycleId; CompileEvidenceCycleId = compileEvidenceCycleId; CompileOperationId = compileOperationId;
            CompileTerminal = compileTerminal; ErrorsVerified = errorsVerified; EvidencePersisted = evidencePersisted; ErrorCount = errorCount; CompileFailure = compileFailure;
        }
    }
    public static class AssetEditorTransitionEvidenceAccess
    {
        public static Func<AssetEditorTransitionEvidence> Read;
    }
    public sealed partial class AssetOperationContext
    {
        internal Action TransitionOwnerBoundary;
        private AssetEditorTransitionEvidence transitionStart;
        private bool transitionVerified;
        public void BeginOwnedEditorTransition()
        {
            Boundary();
            if (OwnedEditorTransition) throw new InvalidOperationException("An original Editor transition is already pending.");
            var snapshot = AssetEditorTransitionEvidenceAccess.Read?.Invoke();
            if (snapshot == null || !snapshot.Fresh || !snapshot.StableEditMode || snapshot.IsUpdating || snapshot.IsCompiling || snapshot.PendingReload || snapshot.ScriptCompilationFailed)
                throw new InvalidOperationException("authoritative_editor_transition_admission_unavailable");
            transitionStart = snapshot; transitionVerified = false; OwnedEditorTransition = true;
        }
        /// <summary>Observe fresh owner facts after the one dispatched native call, under the original operation deadline. Never starts verification/compile/recovery.</summary>
        public IEnumerator WaitForOwnedEditorTransition()
        {
            if (!OwnedEditorTransition || transitionStart == null) throw new InvalidOperationException("No original Editor transition was admitted.");
            // A snapshot sampled before the native call returned is not its completion evidence.
            long returnedSequence = Math.Max(transitionStart.Sequence, AssetEditorTransitionEvidenceAccess.Read?.Invoke()?.Sequence ?? transitionStart.Sequence);
            while (true)
            {
                TransitionOwnerBoundary();
                var snapshot = AssetEditorTransitionEvidenceAccess.Read?.Invoke();
                if (snapshot != null && snapshot.Fresh)
                {
                    if (snapshot.DomainGeneration != transitionStart.DomainGeneration || snapshot.ProducerEpoch != transitionStart.ProducerEpoch)
                        throw new InvalidOperationException("editor_domain_changed: this operation cannot resume after Reload.");
                    if (snapshot.ScriptCompilationFailed) throw new InvalidOperationException("authoritative_compile_failed: " + snapshot.CompileOperationId);
                    bool newCompile = snapshot.CompileCycleId != transitionStart.CompileCycleId;
                    if (newCompile && snapshot.CompileTerminal && snapshot.ErrorsVerified && snapshot.EvidencePersisted &&
                        snapshot.CompileEvidenceCycleId == snapshot.CompileCycleId && (snapshot.ErrorCount > 0 || !string.IsNullOrEmpty(snapshot.CompileFailure)))
                        throw new InvalidOperationException("authoritative_compile_verification_failed: " + snapshot.CompileOperationId + " " + snapshot.CompileFailure);
                    bool compiled = !newCompile || !string.IsNullOrEmpty(snapshot.CompileCycleId) && !string.IsNullOrEmpty(snapshot.CompileOperationId) &&
                        snapshot.CompileEvidenceCycleId == snapshot.CompileCycleId && snapshot.CompileTerminal && snapshot.ErrorsVerified && snapshot.EvidencePersisted && snapshot.ErrorCount == 0 && string.IsNullOrEmpty(snapshot.CompileFailure);
                    if (snapshot.Sequence > returnedSequence && snapshot.StableEditMode && !snapshot.IsUpdating && !snapshot.IsCompiling && !snapshot.PendingReload && compiled)
                    { transitionVerified = true; yield break; }
                }
                yield return null;
            }
        }
        public void EndOwnedEditorTransition()
        {
            if (!OwnedEditorTransition || !transitionVerified) throw new InvalidOperationException("Original Editor transition completion is unverified.");
            OwnedEditorTransition = false; transitionStart = null; Boundary();
        }
    }
}
