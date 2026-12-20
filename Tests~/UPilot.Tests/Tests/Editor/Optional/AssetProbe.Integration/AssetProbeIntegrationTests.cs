// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Codingriver.AssetProbe.Editor;
using CodingRiver.UPilot.AssetProbe;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class AssetProbeIntegrationTests
    {
        [Test] public void EditorTransitionProjectionKeepsMissingCompileEvidenceUnknownAndPreservesOwnerFacts()
        {
            var map = typeof(AssetProbeIntegration).GetMethod("MapEditorTransitionEvidence",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.That(map, Is.Not.Null);
            var snapshotType = map.GetParameters()[0].ParameterType;
            object snapshot = Activator.CreateInstance(snapshotType);
            void Set(string name, object value) => snapshotType.GetField(name).SetValue(snapshot, value);
            Set("factsObserved", true); Set("sequence", 37L); Set("domainGeneration", 4); Set("producerEpoch", "original-epoch");
            Set("status", Enum.Parse(snapshotType.GetField("status").FieldType, "EditModeIdle"));
            Set("compileCycleId", "original-cycle"); Set("isUpdating", true); Set("compilerRunning", true); Set("reloadPending", true);
            var projected = (AssetEditorTransitionEvidence)map.Invoke(null, new[] { snapshot, (object)true, null });
            Assert.That(projected.Fresh && projected.StableEditMode && projected.IsUpdating && projected.IsCompiling && projected.PendingReload, Is.True);
            Assert.That(projected.Sequence, Is.EqualTo(37)); Assert.That(projected.DomainGeneration, Is.EqualTo(4));
            Assert.That(projected.ProducerEpoch, Is.EqualTo("original-epoch")); Assert.That(projected.CompileCycleId, Is.EqualTo("original-cycle"));
            Assert.That(projected.CompileTerminal || projected.ErrorsVerified || projected.EvidencePersisted, Is.False);
            Assert.That(projected.ErrorCount, Is.EqualTo(-1)); Assert.That(projected.CompileEvidenceCycleId, Is.Null);
            Set("sequence", 38L); Set("compilerRunning", false); Set("scriptCompilationFailed", true);
            var stale = (AssetEditorTransitionEvidence)map.Invoke(null, new[] { snapshot, (object)false, null });
            Assert.That(stale.Fresh, Is.False); Assert.That(stale.ScriptCompilationFailed, Is.True);
            Assert.That(projected.Sequence, Is.EqualTo(37)); Assert.That(projected.IsCompiling, Is.True, "An existing projection is immutable.");
        }

        [Test] public void OperationCatalogIncludesRegisteredTemplatesAndActionsWithoutStartingWork()
        {
            var before = AssetOperationService.Observe();
            var method = typeof(AssetProbeIntegration).GetMethod("OperationsCatalog",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            Assert.That(method, Is.Not.Null);
            var catalog = (AssetOperationCatalog)method.Invoke(null, null);
            var material = catalog.creationTemplates.Single(value => value.id == "material");
            Assert.That(material.version, Is.EqualTo("1"));
            Assert.That(material.extension, Is.EqualTo(".mat"));
            Assert.That(material.parameterSchema, Does.Contain("shaderName"));
            Assert.That(catalog.creationTemplates.Select(value => JsonUtility.ToJson(value)),
                Is.EqualTo(AssetCreationTemplates.Catalog().Select(value => JsonUtility.ToJson(value))));
            Assert.That(catalog.projectActions.Select(value => JsonUtility.ToJson(value)),
                Is.EqualTo(AssetProjectActions.Catalog().Select(value => JsonUtility.ToJson(value))));
            var verification = catalog.operations.Single(value => value.id == "asset_verify");
            Assert.That(verification.kind, Is.EqualTo("query"));
            Assert.That(verification.previewRequired, Is.False);
            var wire = JsonUtility.ToJson(catalog);
            Assert.That(wire, Does.Contain("\"creationTemplates\"").And.Contain("\"projectActions\""));
            Assert.That(JsonUtility.ToJson(AssetOperationService.Observe()), Is.EqualTo(JsonUtility.ToJson(before)));
        }

        private const string ScanId = "5a1032f2-b993-412d-84d2-1c9bc0cbf1a0";
        private static AssetProbeStoredReport Report() => new AssetProbeStoredReport {
            scanId = ScanId, snapshotId = "snapshot-a", scan = new AuditRunStatus {
                scanId = ScanId, mode = "PrefabColliderStatistics", status = "completed", terminal = true, cleanupState = "verified",
                requestJson = "{\"scope\":\"PrefabFolder\"}",
                coverage = "complete_within_declared_scope", timeoutSeconds = 600 },
            items = new List<AuditFinding> {
                new AuditFinding { Id = "a", Name = "Alpha", ResultType = "Collider", AssetPath = "Assets/a.prefab", Status = AuditResultStatus.Warning, IsTrigger = true, ComponentType = "BoxCollider" },
                new AuditFinding { Id = "b", Name = "Beta", ResultType = "Collider", AssetPath = "Assets/a.prefab", Status = AuditResultStatus.Info, IsTrigger = false, ComponentType = "SphereCollider" },
                new AuditFinding { Id = "c", Name = "Gamma", ResultType = "Collider", AssetPath = "Assets/c.prefab", Status = AuditResultStatus.Error, IsTrigger = true, ComponentType = "BoxCollider" }
            } };

        [Test] public void WireDefaultsAndExplicitRulesDoNotReadPreferences()
        {
            var request = new AssetProbeRequest { scanId = ScanId, auditType = "DirectDependency",
                scope = new AssetProbeScope { kind = "Asset", targetAssetPath = "Assets/a.prefab" }, rules = new AssetProbeRules { source = "none" } };
            var converted = AssetProbeWire.ToAuditRequest(request);
            Assert.That(converted.timeoutSeconds, Is.EqualTo(600));
            Assert.That(converted.folder, Is.EqualTo("Assets"));
            Assert.That(converted.rules.EnableIgnoreRules, Is.False);
            Assert.That(converted.rules.IgnoreRules, Is.Empty);
            Assert.That(converted.indexSettings.MaxWorkerCount, Is.EqualTo(8));
        }

        [Test] public void PartialWireOptionsPreserveExplicitDefaults()
        {
            var payload = AssetProbeWire.ReadScanRequest("{\"payload\":{\"scanId\":\"" + ScanId + "\",\"auditType\":\"MissingScript\",\"timeoutSec\":600,\"scope\":{\"kind\":\"CurrentScene\"},\"options\":{\"includeInactive\":false}}}");
            var request = AssetProbeWire.ToAuditRequest(payload);
            Assert.That(request.includeInactive, Is.False);
            Assert.That(request.includeDisabled, Is.True);
            Assert.That(request.highFanIn, Is.EqualTo(10));
            Assert.That(request.strategy, Is.EqualTo("Hybrid"));
            Assert.That(request.folder, Is.EqualTo("Assets"));
        }

        [Test] public void InlineRulesAreDeepCopiedWithEnumNames()
        {
            var rule = new AssetProbeRule { enabled = true, target = "AssetPath", matchType = "StartsWith", pattern = "Assets/Skip" };
            var rules = new AssetProbeRules { source = "inline", template = new AssetProbeRuleTemplate { ignoreRules = new[] { rule } } };
            var copied = AssetProbeWire.ConvertRules(rules);
            rule.pattern = "changed";
            Assert.That(copied.IgnoreRules[0].Pattern, Is.EqualTo("Assets/Skip"));
            Assert.That(copied.IgnoreRules[0].Target, Is.EqualTo(AuditRuleTarget.AssetPath));
        }

        [TestCase("CurrentResultStatistics")]
        [TestCase("SessionStatistics")]
        [TestCase("AuditConfiguration")]
        [TestCase("99")]
        public void NonExecutableModesAreRejected(string mode)
        {
            Assert.Throws<ArgumentException>(() => AssetProbeWire.ToAuditRequest(new AssetProbeRequest {
                scanId = ScanId, auditType = mode, scope = new AssetProbeScope { kind = "PrefabFolder", folder = "Assets" } }));
        }

        [Test] public void NullableBooleanFiltersDistinguishFalseAndAbsent()
        {
            var query = AssetProbeWire.ReadStructured<AssetProbeResultsMessage>("{\"payload\":{\"scanId\":\"" + ScanId + "\",\"pageSize\":200,\"view\":\"detail\",\"sortBy\":\"Default\",\"filters\":{\"isTrigger\":false,\"active\":null}}}").payload;
            Assert.That(query.filters.isTrigger, Is.False);
            Assert.That(query.filters.active, Is.Null);
            var result = AssetProbeResultsStore.Page(Report(), query);
            Assert.That(result.items.Select(x => x.finding.Id), Is.EqualTo(new[] { "b" }));
        }

        [Test] public void CursorBindsSnapshotFiltersSortAndPageSize()
        {
            var snapshot = Report();
            var query = new AssetProbeResultsQuery { scanId = ScanId, pageSize = 1 };
            var page = AssetProbeResultsStore.Page(snapshot, query);
            Assert.That(page.hasMore, Is.True);
            query.continuationToken = page.nextContinuationToken;
            Assert.That(AssetProbeResultsStore.Page(snapshot, query).items[0].finding.Id, Is.EqualTo("b"));
            query.sortBy = "Name";
            Assert.Throws<ArgumentException>(() => AssetProbeResultsStore.Page(snapshot, query));
            query.sortBy = "Default"; query.filters.isTrigger = true;
            Assert.Throws<ArgumentException>(() => AssetProbeResultsStore.Page(snapshot, query));
            query.filters.isTrigger = null; query.pageSize = 2;
            Assert.Throws<ArgumentException>(() => AssetProbeResultsStore.Page(snapshot, query));
            query.pageSize = 1; snapshot.snapshotId = "other-snapshot";
            Assert.Throws<ArgumentException>(() => AssetProbeResultsStore.Page(snapshot, query));
        }

        [Test] public void ReturnedRowsCannotMutateTerminalSnapshot()
        {
            var snapshot = Report();
            var result = AssetProbeResultsStore.Page(snapshot, new AssetProbeResultsQuery { scanId = ScanId });
            result.items[0].finding.Name = "changed";
            result.items[0].finding.ComponentCounts.Add(new AuditCountEntry());
            Assert.That(snapshot.items[0].Name, Is.EqualTo("Alpha"));
            Assert.That(snapshot.items[0].ComponentCounts, Is.Empty);
        }

        [Test] public void SummaryAndFilteredTotalsDescribeOnlySelectedRows()
        {
            var result = AssetProbeResultsStore.Page(Report(), new AssetProbeResultsQuery { scanId = ScanId, view = "prefabSummary", search = "a.prefab" });
            Assert.That(result.total, Is.EqualTo(1));
            Assert.That(result.items[0].finding.Count, Is.EqualTo(2));
            Assert.That(result.items[0].finding.TriggerOnCount, Is.EqualTo(1));
            Assert.That(result.items[0].finding.TriggerOffCount, Is.EqualTo(1));
        }

        [TestCase("interrupted", "unverified")]
        [TestCase("completed", "verified")]
        public void CancelRestoredCompactTerminalReceiptPreservesOutcomeAndRejectsUnknownId(string status, string cleanup)
        {
            var before = AuditPluginRuntime.Observe();
            Assert.That(before.hasActiveWork || before.holdsUnityResources || before.cleanupPending, Is.False,
                "This isolated adapter fixture requires an idle plugin; it must not interrupt another scan.");
            const string key = "UPilot.AssetProbe.Accepted.v1";
            string missing = "missing-" + Guid.NewGuid().ToString("N");
            string saved = SessionState.GetString(key, missing);
            var admission = AuditPluginRuntime.AdmissionFailure;
            var failureLogger = SpriteReplaceService.FailureLogger;
            var revealLog = AssetOperationNavigation.RevealLogFile;
            var transitionEvidence = AssetEditorTransitionEvidenceAccess.Read;
            string id = Guid.NewGuid().ToString("D");
            string compact = "{\"items\":[{\"scanId\":\"" + id + "\",\"fingerprint\":\"fixture\","
                + "\"serverLifecycleId\":\"previous-server\",\"interrupted\":{\"scanId\":\"" + id
                + "\",\"mode\":\"MissingScript\",\"status\":\"" + status + "\",\"terminal\":true,"
                + "\"reason\":\"retained original outcome\",\"cleanupState\":\"" + cleanup
                + "\",\"coverage\":\"partial\",\"timeoutSeconds\":600,\"elapsedSeconds\":23.5}}]}";
            AssetProbeIntegration restored = null;
            try
            {
                // Only the compact Editor-session receipt survives this simulated domain boundary.
                Assert.Throws<ArgumentException>(() => AuditPluginRuntime.Status(id));
                SessionState.SetString(key, compact);
                restored = new AssetProbeIntegration();
                for (int repeat = 0; repeat < 2; repeat++)
                {
                    var result = restored.Cancel(id);
                    Assert.That(result.scanId, Is.EqualTo(id));
                    Assert.That(result.terminal, Is.True);
                    Assert.That(result.status, Is.EqualTo(status));
                    Assert.That(result.scan.cleanupState, Is.EqualTo(cleanup));
                    Assert.That(result.scan.reason, Is.EqualTo("retained original outcome"));
                    Assert.That(result.scan.timeoutSeconds, Is.EqualTo(600));
                    Assert.That(result.scan.elapsedSeconds, Is.EqualTo(23.5));
                    Assert.That(result.report.state, Is.EqualTo("not_started"));
                }
                Assert.Throws<ArgumentException>(() => restored.Cancel(Guid.NewGuid().ToString("D")));
                Assert.Throws<ArgumentException>(() => AuditPluginRuntime.Status(id));
                Assert.That(SessionState.GetString(key, ""), Is.EqualTo(compact));
                Assert.That(AuditPluginRuntime.Observe().hasActiveWork, Is.False);
            }
            finally
            {
                // This test never yields or starts a scan; disposing its adapter cannot interrupt other work.
                try { restored?.Dispose(); }
                finally
                {
                    AuditPluginRuntime.AdmissionFailure = admission;
                    SpriteReplaceService.FailureLogger = failureLogger;
                    AssetOperationNavigation.RevealLogFile = revealLog;
                    AssetEditorTransitionEvidenceAccess.Read = transitionEvidence;
                    if (saved == missing) SessionState.EraseString(key);
                    else SessionState.SetString(key, saved);
                }
            }
        }

        [Test] public void SpriteWirePreservesDefaultsAndNullVersusEmptySelection()
        {
            const string source = "\"source\":{\"guid\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"localFileId\":\"9223372036854775807\"}";
            var absent = AssetProbeOperationWire.ReadPayload<AssetProbeSpritePreviewPayload>("{\"payload\":{" + source + "}}").ToRequest();
            Assert.That(absent.source.localFileId, Is.EqualTo("9223372036854775807"));
            Assert.That(absent.recursive && absent.includeInactive && absent.includeImage && absent.includeSpriteRenderer, Is.True);
            Assert.That(absent.selectedItemIds, Is.Null);
            var empty = AssetProbeOperationWire.ReadPayload<AssetProbeSpritePreviewPayload>("{\"payload\":{" + source + ",\"selectedItemIds\":[],\"includeInactive\":false}}").ToRequest();
            Assert.That(empty.selectedItemIds, Is.Not.Null.And.Empty);
            Assert.That(empty.includeInactive, Is.False);
            var explicitNull = AssetProbeOperationWire.ReadPayload<AssetProbeSpritePreviewPayload>("{\"payload\":{\"selectedItemIds\":null}}");
            Assert.That(explicitNull.selectedItemIds, Is.Null);
            var page = AssetProbeOperationWire.ReadPayload<AssetProbeOperationQuery>("{\"payload\":{\"taskIdOrRequestId\":\"original\"}}");
            Assert.That(page.offset, Is.Zero);
            Assert.That(page.limit, Is.EqualTo(100));
            Assert.That(page.taskIdOrRequestId, Is.EqualTo("original"));
        }

        [Test] public void SpriteWireRejectsNumericLocalIdsAndMissingPayloadBeforeAdmission()
        {
            Assert.Throws<ArgumentException>(() => AssetProbeOperationWire.ReadPayload<AssetProbeSpritePreviewPayload>(
                "{\"payload\":{\"source\":{\"guid\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"localFileId\":9223372036854775807}}}"));
            Assert.Throws<ArgumentException>(() => AssetProbeOperationWire.ReadPayload<AssetProbeSpriteApplyPayload>("{}"));
            Assert.Throws<ArgumentException>(() => AssetProbeOperationWire.ReadPayload<AssetProbeSpriteApplyPayload>("{\"payload\":null}"));
        }

        [Test] public void TypedOperationWirePreservesNestedJsonAndNullWithoutExecutingIt()
        {
            const string parameters = "{\"paths\":[\"Assets/界面\"],\"selectedItemIds\":null,\"changes\":{\"setActive\":true,\"active\":false}}";
            var payload = new AssetProbeTypedPreviewPayload { requestId = "original", expectedServerLifecycleId = "server",
                serverLifecycleId = "server", operationId = "prefab_fields", parametersJson = parameters };
            var decoded = AssetProbeOperationWire.ReadPayload<AssetProbeTypedPreviewPayload>(
                "{\"payload\":" + JsonUtility.ToJson(payload) + "}");
            var request = decoded.ToRequest();
            Assert.That(request.requestId, Is.EqualTo("original"));
            Assert.That(request.operationId, Is.EqualTo("prefab_fields"));
            Assert.That(request.parametersJson, Is.EqualTo(parameters));
            Assert.That(decoded.expectedServerLifecycleId, Is.EqualTo(decoded.serverLifecycleId));
        }

        [TestCase("original", "original", "replacement")]
        [TestCase("original", "replacement", "original")]
        [TestCase("replacement", "original", "original")]
        [TestCase("", "", "")]
        public void SpriteAdmissionRequiresBothLifetimesToMatchAuthenticatedBridge(string expected, string dispatched, string authenticated)
        {
            Assert.Throws<InvalidOperationException>(() => AssetProbeOperationWire.RequireServerLifetime(expected, dispatched, authenticated));
            Assert.DoesNotThrow(() => AssetProbeOperationWire.RequireServerLifetime("same", "same", "same"));
        }

        [Test] public void DisposingAdapterDoesNotClearReplacementFailureLogger()
        {
            var before = AuditPluginRuntime.Observe();
            Assert.That(before.hasActiveWork || before.holdsUnityResources || before.cleanupPending, Is.False);
            var admission = AuditPluginRuntime.AdmissionFailure;
            var saved = SpriteReplaceService.FailureLogger;
            var savedLog = AssetOperationNavigation.RevealLogFile;
            var savedEvidence = AssetEditorTransitionEvidenceAccess.Read;
            AssetProbeIntegration adapter = null;
            Action<string, Exception> replacement = (_, __) => { };
            Action replacementLog = () => { };
            Func<AssetEditorTransitionEvidence> replacementEvidence = () => null;
            try
            {
                adapter = new AssetProbeIntegration();
                Assert.That(SpriteReplaceService.FailureLogger, Is.Not.Null);
                SpriteReplaceService.FailureLogger = replacement;
                AssetOperationNavigation.RevealLogFile = replacementLog;
                AssetEditorTransitionEvidenceAccess.Read = replacementEvidence;
                adapter.Dispose();
                Assert.That(SpriteReplaceService.FailureLogger, Is.EqualTo(replacement));
                Assert.That(AssetOperationNavigation.RevealLogFile, Is.EqualTo(replacementLog));
                Assert.That(AssetEditorTransitionEvidenceAccess.Read, Is.EqualTo(replacementEvidence));
                var catalog = adapter.Catalog();
                Assert.That(catalog.activeScanId, Is.Null.Or.Empty);
                Assert.That(catalog.operationCapabilities.operations.Any(x => x.id == "sprite_replace"), Is.True);
            }
            finally
            {
                adapter?.Dispose();
                AuditPluginRuntime.AdmissionFailure = admission;
                SpriteReplaceService.FailureLogger = saved;
                AssetOperationNavigation.RevealLogFile = savedLog;
                AssetEditorTransitionEvidenceAccess.Read = savedEvidence;
            }
        }

        [Test] public async Task ReportIsVerifiedAndRetainedWithoutRestoringExecution()
        {
            string project = Path.Combine(Path.GetTempPath(), "upilot-assetprobe-tests-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(project);
            try
            {
                var report = Report(); report.scan.projectPath = project;
                var receipt = await AssetProbeResultsStore.WriteAsync(project, report, 15);
                Assert.That(receipt.state, Is.EqualTo("verified"));
                Assert.That(receipt.verified, Is.True);
                Assert.That(receipt.retentionRegistered, Is.True);
                Assert.That(receipt.sha256, Has.Length.EqualTo(64));
                var restored = await AssetProbeResultsStore.ReadAsync(project, ScanId);
                Assert.That(restored.scan.terminal, Is.True);
                Assert.That(restored.items.Count, Is.EqualTo(3));
                Assert.That(File.ReadAllBytes(receipt.path).LongLength, Is.EqualTo(receipt.bytes));
            }
            catch (OperationCanceledException) { Assert.Fail("Unexpected test cancellation."); }
            finally { if (Directory.Exists(project)) Directory.Delete(project, true); }
        }
    }
}
