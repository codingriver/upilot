using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    // Physical production-store regression only: no executor, lifecycle state or business callbacks.
    public sealed class FlowStoreLongPathTests
    {
        private const int TotalMilliseconds = 30000;

        [Test]
        public void FileStreamPathConversionPreservesShortAndExplicitPathsAndNormalizesLongRelativeAndUncPaths()
        {
            string relative = Path.Combine("flow-relative", new string('a', 140), new string('b', 140), "..", new string('c', 140), "value.json");
            string unc = @"\\flow-fixture-server\flow-fixture-share\" + new string('a', 140) + "\\" + new string('b', 140) + "\\value.json";
            string extended = @"\\?\C:\flow-explicit\value.json";
            string extendedUnc = @"\\?\UNC\flow-fixture-server\flow-fixture-share\value.json";
            string device = @"\\.\pipe\flow-fixture";
            Assert.That(FlowFileStreamPath.ForIO("short.json"), Is.EqualTo("short.json"));
            Assert.That(FlowFileStreamPath.ForIO(extended), Is.EqualTo(extended));
            Assert.That(FlowFileStreamPath.ForIO(extendedUnc), Is.EqualTo(extendedUnc));
            Assert.That(FlowFileStreamPath.ForIO(device), Is.EqualTo(device));
            if (Path.DirectorySeparatorChar != '\\')
            {
                Assert.That(FlowFileStreamPath.ForIO(relative), Is.EqualTo(relative));
                Assert.That(FlowFileStreamPath.ForIO(unc), Is.EqualTo(unc));
                return;
            }
            string absolute = Path.GetFullPath(relative);
            Assert.That(absolute.Length, Is.GreaterThanOrEqualTo(260));
            Assert.That(FlowFileStreamPath.ForIO(relative), Is.EqualTo(@"\\?\" + absolute));
            Assert.That(FlowFileStreamPath.ForIO(absolute.Replace('\\', '/')), Is.EqualTo(@"\\?\" + absolute));
            Assert.That(FlowFileStreamPath.ForIO(unc), Is.EqualTo(@"\\?\UNC\" + Path.GetFullPath(unc).Substring(2)));
            string drive = Path.GetPathRoot(Path.GetFullPath(Path.GetTempPath()));
            string below = drive + new string('x', 259 - drive.Length);
            string boundary = drive + new string('x', 260 - drive.Length);
            Assert.That(FlowFileStreamPath.ForIO(below), Is.EqualTo(below));
            Assert.That(FlowFileStreamPath.ForIO(boundary), Is.EqualTo(@"\\?\" + boundary));
        }





        private static string LongDirectory(string root, int minimumLength)
        {
            string directory = root;
            while (directory.Length < minimumLength)
                directory = Path.Combine(directory, new string('p', Math.Min(64, Math.Max(1, minimumLength - directory.Length - 1))));
            return directory;
        }

        private static async Task InOwnedDirectory(Action<string, Action> body)
        {
            var elapsed = Stopwatch.StartNew();
            Task deadline = Task.Delay(TotalMilliseconds);
            string temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string root = Path.Combine(temp, "upilot-flow-long-store-" + Guid.NewGuid().ToString("N"));
            void Guard()
            {
                if (elapsed.ElapsedMilliseconds >= TotalMilliseconds)
                    throw new TimeoutException("Original physical-store test budget expired; no new IO is authorized.");
            }
            Task worker = Task.Run(() => {
                Exception primary = null;
                try { Guard(); Directory.CreateDirectory(root); body(root, Guard); Guard(); }
                catch (Exception error) { primary = error; throw; }
                finally
                {
                    if (elapsed.ElapsedMilliseconds >= TotalMilliseconds)
                    {
                        string retained = "Original test budget expired; owned directory retained: " + root;
                        if (primary != null) primary.Data["OwnedDirectoryCleanupUnverified"] = retained;
                        else throw new TimeoutException(retained);
                    }
                    else
                    {
                        try
                        {
                            string resolved = Path.GetFullPath(root);
                            if (Path.GetDirectoryName(resolved) != temp || !Path.GetFileName(resolved).StartsWith("upilot-flow-long-store-", StringComparison.Ordinal))
                                throw new InvalidOperationException("Cleanup escaped the exact owned Temp directory.");
                            Guard(); if (Directory.Exists(resolved)) Directory.Delete(resolved, true); Guard();
                        }
                        catch (Exception cleanup)
                        {
                            if (primary != null) throw new AggregateException("Original failure retained; owned cleanup also failed.", primary, cleanup);
                            throw;
                        }
                    }
                }
            });
            await Task.WhenAny(worker, deadline);
            if (!worker.IsCompleted)
            {
                _ = worker.ContinueWith(ended => { var observed = ended.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                Assert.Fail("Observation expired; the original physical worker is unfinished. Owned directory: " + root);
            }
            try { await worker; }
            catch (OperationCanceledException error) { Assert.Fail("Unexpected physical-store test cancellation: " + error); }
        }

        private static void LegacyShape(Codec codec, out FlowStepSuiteRun suite, out FlowStepRun child)
        {
            var plan = new FlowStepPlan { steps = new[] { new FlowStepItem { instanceId = "physical-fixture", stepId = "fixture.never-executed" } } };
            string run = Guid.NewGuid().ToString("N"), instance = Guid.NewGuid().ToString("N");
            string planHash = FlowStepRunStore.Hash(plan, 1, codec);
            suite = new FlowStepSuiteRun {
                suiteRunId = Guid.NewGuid().ToString("N"), operationId = "physical-store-only", serviceLifecycleId = "fixture-lifetime", editorIdentity = "fixture-editor",
                terminal = true, status = "Succeeded", detail = "first", cursor = 1, startedAtUtcMs = 1000, deadlineUtcMs = 61000, finishedAtUtcMs = 4000,
                plan = new FlowStepSuitePlan { timeoutSeconds = 60, cases = new[] { new FlowStepSuiteCasePlan {
                    caseInstanceId = instance, budgetSeconds = 30, plan = plan, planHash = planHash,
                } } },
                caseRuns = new[] { new FlowStepSuiteCaseResult {
                    caseInstanceId = instance, runId = run, startIntent = true, startCommitted = true, startedAtUtcMs = 2000, deadlineUtcMs = 32000,
                } },
            };
            child = new FlowStepRun {
                runId = run, operationId = suite.operationId, serviceLifecycleId = suite.serviceLifecycleId, editorIdentity = suite.editorIdentity,
                plan = plan, planHash = planHash, gizmosPolicyVersion = 1, terminal = true, status = "Succeeded", cursor = 1,
                startedAtUtcMs = 2000, caseDeadlineUtcMs = 32000, sharedCheckpointJson = "{\"value\":1}",
                steps = new List<FlowStepRecord> { new FlowStepRecord { instanceId = "physical-fixture" } },
            };
        }

        private static FlowSuiteCheckpointV2 PhysicalShape(string commit) => new FlowSuiteCheckpointV2 {
            storageFormatVersion = 2, revision = 1, commitId = commit,
            suite = new FlowStepSuiteRun { version = 2, plan = null, acceptanceSnapshot = null, storageCommitId = commit },
            acceptedPlan = new FlowAcceptedPlanCheckpoint {
                canonicalJson = "{\"physicalFixture\":true}", hashFormat = FlowCanonicalJson.Format,
                sha256 = FlowCanonicalJson.Hash("{\"physicalFixture\":true}"), sourceJson = "{}", sourceMapJson = "{}",
            },
        };

        private sealed class Codec : IFlowPersistenceCodec
        {
            public string SerializePlanHashProjection(FlowStepPlan value, int policy) => Write(value);
            public string SerializeStepRun(FlowStepRun value, bool pretty) => Write(value);
            public FlowStepRun DeserializeStepRun(string json) => Read<FlowStepRun>(json);
            public string SerializeSuiteRun(FlowStepSuiteRun value, bool pretty) => Write(value);
            public FlowStepSuiteRun DeserializeSuiteRun(string json) => Read<FlowStepSuiteRun>(json);
            public string SerializeSuiteEnvelope(FlowSuiteRunEnvelope value, bool pretty) => Write(value);
            public FlowSuiteRunEnvelope DeserializeSuiteEnvelope(string json) => Read<FlowSuiteRunEnvelope>(json);
            public string SerializeSuitePlan(FlowStepSuitePlan value, bool pretty) => Write(value);
            public string SerializeSuiteRequest(FlowStepSuiteRequest value) => Write(value);
            public string SerializeAcceptance(FlowStepSuiteAcceptanceSnapshot value) => Write(value);
            public string SerializeMetadata(FlowStepMetadata value) => Write(value);
            public FlowStepMetadata DeserializeMetadata(string json) => Read<FlowStepMetadata>(json);
            private static string Write<T>(T value)
            {
                using var stream = new MemoryStream(); new DataContractJsonSerializer(typeof(T)).WriteObject(stream, value);
                return Encoding.UTF8.GetString(stream.ToArray());
            }
            private static T Read<T>(string json)
            {
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
            }
        }
    }
}
