using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Frozen original owner result. No status remapping, row flattening or eager artifact reads.</summary>
    public sealed class FlowRunResult
    {
        public string StateJson { get; }
        public string SuiteRunId { get; }
        public string OperationId { get; }
        public string Status { get; }
        public string ErrorCode { get; }
        public string Detail { get; }
        public string BusinessOutcome { get; }
        public string CleanupOutcome { get; }
        public string EvidenceOutcome { get; }
        public string ReportOutcome { get; }
        public bool Started { get; }
        public bool Terminal { get; }
        public bool EmptySelection { get; }
        public bool CancelRequested { get; }
        public IReadOnlyList<FlowCaseRunResult> Cases { get; }
        public int ExitCode => EmptySelection ? 0 : !Terminal ? 2
            : Status == "Succeeded" || Status == "SucceededWithWarnings" || Status == "Skipped" ? 0 : Status == "Failed" ? 1 : 2;
        private readonly string _suiteJson;

        private FlowRunResult(string stateJson, string projectRoot, IReadOnlyDictionary<string, string> sourcePaths,
            bool empty = false, string error = null, string detail = null)
        {
            StateJson = stateJson;
            EmptySelection = empty;
            if (empty || error != null)
            {
                Status = "NotStarted"; ErrorCode = error; Detail = detail;
                BusinessOutcome = "NotStarted"; CleanupOutcome = "NotRequired";
                EvidenceOutcome = "NotRequired"; ReportOutcome = "NotStarted";
                Cases = Array.AsReadOnly(Array.Empty<FlowCaseRunResult>());
                return;
            }
            var state = JsonUtility.FromJson<FlowClientState>(stateJson);
            var suite = state?.domain;
            if (state?.ok != true || !state.terminal || suite == null || !suite.terminal
                || string.IsNullOrWhiteSpace(suite.suiteRunId) || string.IsNullOrWhiteSpace(suite.operationId)
                || suite.suiteRunId != state.suiteRunId || suite.operationId != state.operationId || suite.status != state.status)
                throw new InvalidDataException("FLOW_TERMINAL_IDENTITY_REQUIRED");
            _suiteJson = JsonUtility.ToJson(suite);
            SuiteRunId = suite.suiteRunId; OperationId = suite.operationId; Status = suite.status;
            Started = true; Terminal = true; CancelRequested = suite.cancelRequested;
            ErrorCode = suite.errorCode; Detail = suite.detail;
            BusinessOutcome = suite.businessOutcome; CleanupOutcome = suite.cleanupOutcome;
            EvidenceOutcome = suite.evidenceOutcome; ReportOutcome = suite.reportOutcome;
            Cases = Array.AsReadOnly((suite.caseRuns ?? Array.Empty<FlowStepSuiteCaseResult>()).Select(item =>
                new FlowCaseRunResult(item, suite.suiteRunId, suite.operationId, projectRoot,
                    sourcePaths != null && sourcePaths.TryGetValue(item.caseId, out string path) ? path : null)).ToArray());
        }

        public static FlowRunResult FromTerminalJson(string stateJson, string projectRoot)
            => new(stateJson, Path.GetFullPath(projectRoot), null);
        internal static FlowRunResult FromTerminal(string stateJson, string projectRoot, IReadOnlyDictionary<string, string> sourcePaths)
            => new(stateJson, Path.GetFullPath(projectRoot), sourcePaths);
        internal static FlowRunResult Empty(string importJson) => new(importJson, null, null, empty: true);
        internal static FlowRunResult Rejected(string importJson) => new(importJson, null, null,
            error: "FLOW_YAML_IMPORT_REJECTED", detail: importJson);

        /// <summary>A detached copy of the original native suite; editing it cannot change this result or the executor.</summary>
        public FlowStepSuiteRun ReadSuiteSnapshot() => _suiteJson == null ? null : JsonUtility.FromJson<FlowStepSuiteRun>(_suiteJson);
    }

    /// <summary>One original Case occurrence, including its separate data selection and outcome dimensions.</summary>
    public sealed class FlowCaseRunResult
    {
        private readonly FlowStepSuiteCaseResult _case;
        private readonly string _suiteRunId, _operationId, _projectRoot, _snapshotJson;
        public string CaseId => _case.caseId;
        public string CaseInstanceId => _case.caseInstanceId;
        public string RowId => _case.rowId;
        public string RunId => _case.runId;
        public string DisplayName => _case.displayName;
        public string Status => _case.status;
        public string BusinessOutcome => _case.businessOutcome;
        public string CleanupOutcome => _case.cleanupOutcome;
        public string EvidenceOutcome => _case.evidenceOutcome;
        public string ReportOutcome => _case.reportOutcome;
        public string ErrorCode => _case.errorCode;
        public string Detail => _case.detail;
        public bool Started => _case.startCommitted;
        internal string EvidenceProjectRoot => _projectRoot;
        public string SourcePath { get; }

        internal FlowCaseRunResult(FlowStepSuiteCaseResult value, string suiteRunId, string operationId, string projectRoot, string sourcePath)
        {
            _snapshotJson = JsonUtility.ToJson(value);
            _case = JsonUtility.FromJson<FlowStepSuiteCaseResult>(_snapshotJson);
            _suiteRunId = suiteRunId; _operationId = operationId; _projectRoot = projectRoot; SourcePath = sourcePath;
        }
        public FlowStepSuiteCaseResult ReadSnapshot() => JsonUtility.FromJson<FlowStepSuiteCaseResult>(_snapshotJson);

        public async Task<FlowCaseEvidence> ReadEvidenceAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                if (!Started) throw new InvalidOperationException("FLOW_CASE_NOT_STARTED: " + CaseInstanceId);
                var artifacts = _case.artifacts ?? Array.Empty<FlowReportArtifact>();
                var checkpoint = artifacts.SingleOrDefault(item => item.kind == "executionCheckpoint")
                    ?? throw new InvalidDataException("FLOW_CASE_CHECKPOINT_REQUIRED: " + RunId);
                var summary = artifacts.SingleOrDefault(item => item.kind == "summary")
                    ?? throw new InvalidDataException("FLOW_CASE_SUMMARY_REQUIRED: " + RunId);
                return await Task.Run(() => {
                    cancellationToken.ThrowIfCancellationRequested();
                    string checkpointJson = FlowResultEvidence.ReadText(checkpoint, _projectRoot);
                    string summaryJson = FlowResultEvidence.ReadText(summary, _projectRoot);
                    cancellationToken.ThrowIfCancellationRequested();
                    return new FlowCaseEvidence(_suiteRunId, _operationId, RunId, checkpointJson, summaryJson, _projectRoot, cancellationToken);
                }, cancellationToken);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); throw; }
        }
    }

    /// <summary>Verified original report plus immutable occurrence coordinates. The execution checkpoint stays private.</summary>
    public sealed class FlowCaseEvidence
    {
        public string SummaryJson { get; }
        public string SourceMapJson { get; }
        public IReadOnlyList<FlowResultOccurrence> Occurrences { get; }

        internal FlowCaseEvidence(string suiteRunId, string operationId, string runId, string checkpointJson, string summaryJson,
            string projectRoot, CancellationToken cancellationToken)
        {
            var parent = FlowCheckpointEvidenceStore.Read(checkpointJson, projectRoot, cancellationToken.ThrowIfCancellationRequested);
            var child = parent?.activeChild;
            var summary = JsonUtility.FromJson<FlowReportSummary>(summaryJson);
            if (parent?.suite?.suiteRunId != suiteRunId || parent.suite.operationId != operationId
                || child?.header?.runId != runId || child.header.operationId != operationId
                || summary?.runId != runId || summary.operationId != operationId)
                throw new InvalidDataException("FLOW_CASE_EVIDENCE_IDENTITY_MISMATCH");
            if (parent.storageFormatVersion == 3 && child.header.reportCommitJson != summaryJson)
                throw new InvalidDataException("FLOW_CASE_SUMMARY_REFERENCE_MISMATCH");
            SummaryJson = summaryJson;
            SourceMapJson = parent.acceptedPlan.sourceMapJson;
            var sourceMap = FlowJsonCodec.ParseObject(SourceMapJson);
            Occurrences = Array.AsReadOnly(child.occurrences.Select(occurrence => {
                var step = child.header.steps[occurrence.recordIndex];
                var reported = summary.cases.Single(value => value.id == step.instanceId);
                if (reported.nodeId != occurrence.nodeId || reported.outcome != step.outcome.ToString())
                    throw new InvalidDataException("FLOW_OCCURRENCE_EVIDENCE_MISMATCH");
                return new FlowResultOccurrence(occurrence.nodeId, step.instanceId, occurrence.phase,
                    FlowJsonSchema.Property(FlowJsonSchema.Property(sourceMap, occurrence.nodeId), "sourcePath")?.Value,
                    JsonUtility.ToJson(reported), JsonUtility.ToJson(new LoopCoordinates { items = occurrence.loopAncestry }));
            }).ToArray());
        }
        public FlowReportSummary ReadSummarySnapshot() => JsonUtility.FromJson<FlowReportSummary>(SummaryJson);
        [Serializable] private sealed class LoopCoordinates { public FlowLoopCoordinateCheckpoint[] items; }
    }

    public sealed class FlowResultOccurrence
    {
        public string NodeId { get; }
        public string InstanceId { get; }
        public string Phase { get; }
        public string SourcePath { get; }
        public string LoopCoordinatesJson { get; }
        private readonly string _recordJson;
        internal FlowResultOccurrence(string nodeId, string instanceId, string phase, string sourcePath, string recordJson, string loopsJson)
        { NodeId = nodeId; InstanceId = instanceId; Phase = phase; SourcePath = sourcePath; _recordJson = recordJson; LoopCoordinatesJson = loopsJson; }
        public FlowReportCase ReadSnapshot() => JsonUtility.FromJson<FlowReportCase>(_recordJson);
        public string ReadCommittedOutputsJson()
        {
            try
            {
                var record = ReadSnapshot();
                if (!record.outputsCommitted || string.IsNullOrEmpty(record.outputsJson)
                    || FlowResultEvidence.Hash(Encoding.UTF8.GetBytes(record.outputsJson)) != record.outputsSha256)
                    throw new InvalidDataException("FLOW_COMMITTED_OUTPUT_EVIDENCE_REQUIRED: " + InstanceId);
                FlowJsonCodec.ValidateArtifactJson(record.outputsJson);
                return record.outputsJson;
            }
            catch (Exception error) { CodingRiver.UPilot.Logger.LogException(error); throw; }
        }
    }

    internal static class FlowResultEvidence
    {
        internal static string ReadText(FlowReportArtifact artifact, string projectRoot)
        {
            string path = !string.IsNullOrWhiteSpace(artifact.path) ? artifact.path : artifact.projectRelativePath;
            if (string.IsNullOrWhiteSpace(path)) throw new InvalidDataException("FLOW_ARTIFACT_PATH_REQUIRED");
            if (!Path.IsPathRooted(path)) path = Path.Combine(projectRoot, path);
            path = Path.GetFullPath(path);
            if (!UPilotOutputRetention.IsInside(path, projectRoot)) throw new InvalidDataException("FLOW_ARTIFACT_OUTSIDE_PROJECT");
            UPilotOutputRetention.RequireSafePath(path);
            if (artifact.referenceVersion == 1)
            {
                if (path != artifact.path) throw new InvalidDataException("FLOW_ARTIFACT_RECORD_PATH_INVALID");
                return FlowReportStream.ReadValue(artifact, () => { });
            }
            if (artifact.referenceVersion == 2)
            {
                if (artifact.path != path || artifact.bytes < 0 || artifact.bytes > int.MaxValue) throw new InvalidDataException("FLOW_UNITY_LOG_REFERENCE");
                FlowUnityLogFormat.VerifyFull(artifact, null, stage: "exportVerify", reason: "independentAudit"); if (artifact.bytes == 0) return string.Empty;
                using var s = new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite); s.Position=artifact.offset;
                FlowUnityLogFormat.WarnFullRead(s.Length, artifact.offset, artifact.bytes, artifact.recordId, artifact.runId, "exportRead", "materializeText");
                var range = new byte[(int)artifact.bytes]; int n=0; while (n<range.Length) { int count=s.Read(range,n,range.Length-n); if(count==0) throw new EndOfStreamException(); n+=count; }
                if (Hash(range)!=artifact.sha256) throw new InvalidDataException("FLOW_UNITY_LOG_HASH"); return new UTF8Encoding(false,true).GetString(range);
            }
            byte[] bytes = File.ReadAllBytes(path);
            if (bytes.LongLength != artifact.bytes || Hash(bytes) != artifact.sha256)
                throw new InvalidDataException("FLOW_ARTIFACT_BYTES_UNVERIFIED: " + path);
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        internal static string Hash(byte[] bytes)
        { using var hash = SHA256.Create(); return BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant(); }
    }
}
