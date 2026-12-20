using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Exact invocation coordinates; iterations are zero based, or -1 outside a loop.</summary>
    public sealed class FlowPredicateScope
    {
        public string RunId { get; }
        public string SelectionId { get; }
        public string CaseId { get; }
        public string CaseActivationId { get; }
        public string LoopDefinitionId { get; }
        public string LoopActivationId { get; }
        public int Iteration { get; }
        public FlowPredicateScope(string runId, string selectionId, string caseId, string caseActivationId,
            string loopDefinitionId = "", string loopActivationId = "", int iteration = -1)
        {
            RunId = runId; SelectionId = selectionId; CaseId = caseId; CaseActivationId = caseActivationId;
            LoopDefinitionId = loopDefinitionId; LoopActivationId = loopActivationId; Iteration = iteration;
        }
    }

    public sealed class FlowPredicateOutputQuery
    {
        public string PlanHash { get; }
        public FlowPredicateScope Scope { get; }
        public string ProducerNodeId { get; }
        public string TypeIdentity { get; }
        public string ImplementationRevision { get; }
        public FlowPredicateOutputQuery(string planHash, FlowPredicateScope scope, string producerNodeId,
            string typeIdentity, string implementationRevision)
        { PlanHash = planHash; Scope = scope; ProducerNodeId = producerNodeId; TypeIdentity = typeIdentity; ImplementationRevision = implementationRevision; }
    }

    public enum FlowPredicateOutputStatus { Available, Missing, Stale, Failed, Uncommitted, Unverified }
    public enum FlowPredicateProducerOutcome { Unknown, Succeeded, SucceededWithWarnings, Failed, Skipped, Canceled }

    /// <summary>A detached persisted occurrence; supplying it does not commit any outputs.</summary>
    public sealed class FlowPredicateOutputOccurrence
    {
        public string PlanHash { get; }
        public FlowPredicateScope Scope { get; }
        public string ProducerNodeId { get; }
        public string TypeIdentity { get; }
        public string ImplementationRevision { get; }
        public string OccurrenceId { get; }
        public FlowPredicateProducerOutcome Outcome { get; }
        public bool OutputsCommitted { get; }
        public bool CleanupVerified { get; }
        public string OutputsJson { get; }
        public string OutputsSha256 { get; }
        public FlowPredicateOutputOccurrence(string planHash, FlowPredicateScope scope, string producerNodeId,
            string typeIdentity, string implementationRevision, string occurrenceId, FlowPredicateProducerOutcome outcome,
            bool outputsCommitted, bool cleanupVerified, string outputsJson, string outputsSha256)
        {
            PlanHash = planHash; Scope = scope; ProducerNodeId = producerNodeId; TypeIdentity = typeIdentity;
            ImplementationRevision = implementationRevision; OccurrenceId = occurrenceId; Outcome = outcome;
            OutputsCommitted = outputsCommitted; CleanupVerified = cleanupVerified;
            OutputsJson = outputsJson; OutputsSha256 = outputsSha256;
        }
    }

    public sealed class FlowPredicateOutputLookup
    {
        public FlowPredicateOutputStatus Status { get; }
        public FlowPredicateOutputOccurrence Occurrence { get; }
        public FlowPredicateOutputLookup(FlowPredicateOutputStatus status, FlowPredicateOutputOccurrence occurrence = null)
        { Status = status; Occurrence = occurrence; }
    }

    /// <summary>Read one exact persisted occurrence from an immutable in-memory snapshot.
    /// The owner prepares persisted evidence before calling; resolution must not block on IO,
    /// dispatch, poll, replay, advance execution, or select latest-by-name.</summary>
    public interface IFlowPredicateOutputResolver
    {
        FlowPredicateOutputLookup Resolve(FlowPredicateOutputQuery query);
    }

    public sealed class FlowPredicateOperandEvidence
    {
        public string Kind { get; }
        public string Reference { get; }
        public FlowPredicateScope Scope { get; }
        public string JsonPointer { get; }
        public string OccurrenceId { get; }
        public string ValueJson { get; }
        public string SourceSha256 { get; }
        public FlowPredicateOperandEvidence(string kind, string reference, FlowPredicateScope scope,
            string jsonPointer, string occurrenceId, string valueJson, string sourceSha256)
        {
            Kind = kind; Reference = reference; Scope = scope; JsonPointer = jsonPointer;
            OccurrenceId = occurrenceId; ValueJson = valueJson; SourceSha256 = sourceSha256;
        }
    }

    /// <summary>Pure proposed Action inputs. Only the original owner can commit these bytes to its record.</summary>
    public sealed class FlowActionBindingResult
    {
        public bool Ok { get; }
        public string InputsJson { get; }
        public string SourcesJson { get; }
        public string InputsSha256 { get; }
        public string SourcesSha256 { get; }
        public string ErrorCode { get; }
        public string ErrorMessage { get; }
        public Exception Exception { get; }
        public IReadOnlyList<FlowPredicateOperandEvidence> Operands { get; }
        public FlowActionBindingResult(bool ok, string inputsJson, string sourcesJson, string inputsSha256, string sourcesSha256,
            string code, string message, Exception exception, IEnumerable<FlowPredicateOperandEvidence> operands)
        {
            Ok = ok; InputsJson = inputsJson; SourcesJson = sourcesJson; InputsSha256 = inputsSha256; SourcesSha256 = sourcesSha256;
            ErrorCode = code; ErrorMessage = message; Exception = exception;
            Operands = Array.AsReadOnly((operands ?? Array.Empty<FlowPredicateOperandEvidence>()).ToArray());
        }
    }

    public sealed class FlowPredicateResult
    {
        public bool? Value { get; }
        public bool Ok => Value.HasValue;
        public string ErrorCode { get; }
        public string ErrorMessage { get; }
        /// <summary>The original resolver/parser exception, for the caller's mandatory diagnostics sink.</summary>
        public Exception Exception { get; }
        public IReadOnlyList<FlowPredicateOperandEvidence> Operands { get; }
        public FlowPredicateResult(bool? value, string code, string message, Exception exception,
            IEnumerable<FlowPredicateOperandEvidence> operands)
        {
            Value = value; ErrorCode = code; ErrorMessage = message; Exception = exception;
            Operands = Array.AsReadOnly((operands ?? Array.Empty<FlowPredicateOperandEvidence>()).ToArray());
        }
    }
}
