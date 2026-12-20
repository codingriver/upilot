using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml.Linq;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Pure definition/retention regressions. No Unity APIs, native provider, business factory, clock or IO.
    public sealed class FlowFixtureGroupContractTests
    {
        internal const string FixtureGroup = "{\"contractVersion\":1,\"groupId\":\"group\",\"selectionIds\":[\"row0\",\"row1\"],"
            + "\"host\":{\"kind\":\"EditorWindow\",\"typeName\":\"Example.Window, Example.Assembly\",\"acquisitionPolicy\":\"BorrowExact\",\"closePolicy\":\"LeaveOpen\","
            + "\"windowHandle\":\"window:11111111222233334444555555555555:123\"},\"uiSession\":{\"providerId\":\"explicit-provider\"},"
            + "\"sharedStateSchema\":{\"type\":\"object\",\"properties\":{\"count\":{\"type\":\"integer\"}},\"required\":[\"count\"],\"additionalProperties\":false},"
            + "\"sharedStateDefaults\":{\"count\":0},\"budget\":{\"acquireMs\":1000,\"releaseMs\":2000}}";
        private const string Request = "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"fixture contract\",\"budget\":{\"totalMs\":1000000},"
            + "\"caseDefinitions\":[{\"caseId\":\"case\",\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[]},"
            + "\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[]}}],\"selection\":["
            + "{\"selectionId\":\"row0\",\"caseId\":\"case\",\"inputs\":{}},{\"selectionId\":\"row1\",\"caseId\":\"case\",\"inputs\":{}},"
            + "{\"selectionId\":\"row2\",\"caseId\":\"case\",\"inputs\":{}}]}";
        // Frozen-before projection, hand-transcribed from its empty-sequence budget and projection rules.
        // Fixed bytes and digest are deliberately not obtained by invoking the modified compiler.
        private const string BeforeGolden = @"{""budget"":{""caseDispatchMs"":60000,""caseEvidenceMs"":60000,""policy"":""suite-v1-complete/1"",""suiteReportMs"":60000,""totalMs"":1000000,""worstCaseMs"":420000},""caseDefinitions"":[{""caseId"":""case"",""finally"":{""children"":[],""kind"":""Sequence"",""nodeId"":""finally"",""worstCaseMs"":0},""normal"":{""children"":[],""kind"":""Sequence"",""nodeId"":""normal"",""worstCaseMs"":0},""parameterDefaults"":{},""parametersSchema"":{""additionalProperties"":false,""properties"":{},""type"":""object""},""worstCaseMs"":60000}],""controlPolicy"":{""loopLimitOutcome"":""LimitExceeded"",""maxTransitionsPerTick"":256,""unknownPredicateOutcome"":""Failed"",""worstCaseTransitions"":24},""format"":""upilot.flow.compiled"",""name"":""fixture contract"",""requirements"":{""editorModes"":[""EditMode"",""Paused"",""PlayMode""],""requiresReady"":true},""schemaVersion"":2,""selection"":[{""caseId"":""case"",""inputs"":{},""selectionId"":""row0"",""worstCaseMs"":120000},{""caseId"":""case"",""inputs"":{},""selectionId"":""row1"",""worstCaseMs"":120000},{""caseId"":""case"",""inputs"":{},""selectionId"":""row2"",""worstCaseMs"":120000}]}";
        private const string BeforeGoldenSha256 = "340f255b927d11fbef352951ca2963ee6ec856a1f9f02957af55e92a6f467cf0";
        private const string BeforeProtocolZero = @"{""acceptedPlan"":{""canonicalJson"":null,""hashFormat"":null,""sha256"":null,""sourceJson"":null,""sourceMapJson"":null},""activeChild"":null,""commitId"":null,""revision"":0,""storageFormatVersion"":2,""suite"":{""acceptanceSnapshot"":null,""acceptanceSnapshotContractVersion"":0,""acceptanceSnapshotOutcome"":""Unknown"",""artifacts"":[],""budgetPolicyVersion"":0,""businessOutcome"":""Pending"",""cancelRequested"":false,""caseRuns"":[],""caseVerificationWorkPending"":false,""childInitializationCompleted"":false,""cleanupOutcome"":""Pending"",""cursor"":0,""deadlineUtcMs"":0,""detail"":"""",""editorIdentity"":null,""errorCode"":"""",""evidenceOutcome"":""Pending"",""finishedAtUtcMs"":0,""operationId"":null,""pendingCompletionCode"":"""",""pendingCompletionDetail"":"""",""pendingCompletionStatus"":"""",""persistenceOutcome"":""Pending"",""plan"":null,""planHash"":null,""reportDeadlineUtcMs"":0,""reportDirectory"":"""",""reportOutcome"":""Pending"",""reportWorkPending"":false,""serviceLifecycleId"":null,""stage"":""BetweenCases"",""startedAtUtcMs"":0,""status"":""Running"",""storageCommitId"":"""",""storagePhase"":"""",""storageWorkPending"":false,""suiteRunId"":null,""terminal"":false,""version"":2}}";
        private const string BeforeProtocolOne = @"{""acceptedPlan"":{""canonicalJson"":null,""hashFormat"":null,""sha256"":null,""sourceJson"":null,""sourceMapJson"":null},""activeChild"":null,""commitId"":null,""pause"":{""caseBoundaryStop"":false,""commands"":[],""grantId"":null,""grantedOccurrenceId"":null,""mode"":""Running""},""phaseProtocolVersion"":1,""revision"":0,""storageFormatVersion"":2,""suite"":{""acceptanceSnapshot"":null,""acceptanceSnapshotContractVersion"":0,""acceptanceSnapshotOutcome"":""Unknown"",""artifacts"":[],""budgetPolicyVersion"":0,""businessOutcome"":""Pending"",""cancelRequested"":false,""caseRuns"":[],""caseVerificationWorkPending"":false,""childInitializationCompleted"":false,""cleanupOutcome"":""Pending"",""cursor"":0,""deadlineUtcMs"":0,""detail"":"""",""editorIdentity"":null,""errorCode"":"""",""evidenceOutcome"":""Pending"",""finishedAtUtcMs"":0,""operationId"":null,""pendingCompletionCode"":"""",""pendingCompletionDetail"":"""",""pendingCompletionStatus"":"""",""persistenceOutcome"":""Pending"",""plan"":null,""planHash"":null,""reportDeadlineUtcMs"":0,""reportDirectory"":"""",""reportOutcome"":""Pending"",""reportWorkPending"":false,""serviceLifecycleId"":null,""stage"":""BetweenCases"",""startedAtUtcMs"":0,""status"":""Running"",""storageCommitId"":"""",""storagePhase"":"""",""storageWorkPending"":false,""suiteRunId"":null,""terminal"":false,""version"":2}}";
        private sealed class Host : IFlowPlanValidationHost
        {
            public readonly List<Exception> Errors = new();
            public IEnumerable<FlowDiagnostic> ValidateArguments(FlowStepPlan plan, int index, FlowStepDescriptor descriptor, Func<IFlowStep> createStep)
                => throw new InvalidOperationException("Empty definitions cannot request business validation.");
            public IEnumerable<FlowDiagnostic> ValidateLogPolicy(FlowLogRule[] rules) => Array.Empty<FlowDiagnostic>();
            public void ReportValidationException(Exception exception, string id, int index) => Errors.Add(exception);
        }
        private static string WithGroups(string groups) => Request.Substring(0, Request.Length - 1) + ",\"fixtureGroups\":" + groups + "}";
        private static FlowCompileResult Compile(string json) => new FlowPlanCompiler(
            new FlowStepRegistry(Array.Empty<FlowStepRegistrationCandidate>(), error => Assert.Fail(error.ToString())), new Host()).Compile(new FlowPlanRequest(json));
        private static string Diagnostics(FlowCompileResult result) => string.Join(";", result.Diagnostics.Select(d => d.Code + ":" + d.Path + ":" + d.Message));
        private static FlowPlan Accepted(string groups = null)
        {
            var result = Compile(WithGroups(groups ?? "[" + FixtureGroup + "]"));
            Assert.That(result.Ok, Is.True, Diagnostics(result)); return result.Plan;
        }
        private static void Rejected(string groups, string code = null)
        {
            var result = Compile(WithGroups(groups)); Assert.That(result.Ok, Is.False); Assert.That(result.Plan, Is.Null);
            if (code != null) Assert.That(result.Diagnostics.Any(d => d.Code == code), Is.True, Diagnostics(result));
        }
        private static XElement At(XElement raw, params string[] path)
        { foreach (string key in path) raw = FlowJsonSchema.Property(raw, key); Assert.That(raw, Is.Not.Null); return raw; }
        private static void Set(XElement raw, string value, params string[] path)
        {
            var target = At(raw, path); var replacement = FlowJsonCodec.ParseJson(value);
            target.ReplaceWith(new XElement(target.Name, replacement.Attributes(), replacement.Nodes()));
        }
        private static void CompiledRejected(FlowPlan plan, Action<XElement> mutate)
        {
            var raw = FlowJsonCodec.ParseObject(plan.CanonicalJson); mutate(raw); string forged = FlowCanonicalJson.Write(raw);
            // Rehashing cannot authorize contradictory compiled ordinals or reserves.
            var result = new FlowCompiledPlanReader().Read(forged, plan.HashFormat, FlowCanonicalJson.Hash(forged), plan.SourceJson, plan.SourceMapJson);
            Assert.That(result.Ok, Is.False); Assert.That(result.Plan, Is.Null);
        }















        [Test]
        public void BorrowCannotAcquireCloseRightsAndOwnedCannotAcceptFabricatedExistingHandles()
        {
            Rejected("[" + FixtureGroup.Replace("LeaveOpen", "CloseOwned") + "]", "FLOW_FIXTURE_CLOSE_POLICY");
            Rejected("[" + FixtureGroup.Replace("BorrowExact", "CreateOwned") + "]", "FLOW_FIXTURE_WINDOW_HANDLE");
            Rejected("[" + FixtureGroup.Replace("BorrowExact", "ReopenFrozenMatches").Replace("window:11111111222233334444555555555555:123", "0") + "]", "FLOW_FIXTURE_WINDOW_HANDLE");
            Rejected("[" + FixtureGroup.Replace("\"providerId\":\"explicit-provider\"", "\"providerId\":\"explicit-provider\",\"unknown\":true") + "]", "FLOW_UNKNOWN_FIELD");
            Rejected("[" + FixtureGroup.Replace("\"contractVersion\":1", "\"contractVersion\":3") + "]", "FLOW_INTEGER_RANGE");
        }









        private static FlowSuiteCheckpointV2 Checkpoint(FlowPlan plan) => new() {
            storageFormatVersion = 2, revision = 1, commitId = "original-commit", phaseProtocolVersion = 2,
            pause = new FlowPauseCheckpoint { mode = "Running", commands = Array.Empty<FlowControlCommandCheckpoint>() },
            acceptedPlan = new FlowAcceptedPlanCheckpoint { canonicalJson = plan.CanonicalJson, hashFormat = plan.HashFormat,
                sha256 = plan.PlanHash, sourceJson = plan.SourceJson, sourceMapJson = plan.SourceMapJson },
            suite = new FlowStepSuiteRun { version = 2, budgetPolicyVersion = 2, suiteRunId = "suite-original", operationId = "op-original",
                serviceLifecycleId = "service-original", editorIdentity = "editor-original", planHash = plan.PlanHash,
                startedAtUtcMs = 10000000, deadlineUtcMs = 10000000 + plan.TotalBudgetMs, storageCommitId = "original-commit",
                caseRuns = plan.Suite.Selection.Select((row, i) => new FlowStepSuiteCaseResult {
                    rowId = row.SelectionId, caseId = row.CaseId, runId = "child-original-" + i, caseInstanceId = "activation-original-" + i,
                }).ToArray() },
            fixtureGroups = plan.Suite.FixtureGroups.Select(group => new FlowFixtureGroupCheckpoint {
                groupId = group.GroupId, state = "NotAcquired", sharedStateJson = group.SharedStateDefaultsJson, sharedStateRevision = 0,
            }).ToArray(),
        };
        private static void InvalidCheckpoint(Action<FlowSuiteCheckpointV2> change)
        {
            var envelope = Checkpoint(Accepted()); change(envelope); var result = FlowV2CheckpointValidator.ValidateSuite(envelope);
            Assert.That(result.StructurallyValid, Is.False); Assert.That(result.Exception, Is.Not.Null);
            Assert.That(result.Exception, Is.Not.InstanceOf<NullReferenceException>());
        }














    }
}
