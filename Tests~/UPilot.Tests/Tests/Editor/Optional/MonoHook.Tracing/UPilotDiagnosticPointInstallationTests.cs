// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Tests
{
    public sealed class UPilotDiagnosticPointInstallationTests
    {
        private static readonly Type[] ProviderTypes =
        {
            typeof(UPilotAssetImportCallbacksTracePoint), typeof(UPilotAssetImportAllAssetsTracePoint),
            typeof(UPilotScriptedImporterTracePoint), typeof(UPilotImportAssetRequestTracePoint),
            typeof(UPilotSaveAndReimportTracePoint), typeof(UPilotAssetRefreshTracePoint),
            typeof(UPilotAssetImportBatchTracePoint), typeof(UPilotCompilationTracePoint),
            typeof(UPilotAssemblyReloadTracePoint), typeof(UPilotBuildPlayerTracePoint),
            typeof(UPilotResourcesLoadTracePoint), typeof(UPilotResourcesLoadAllTracePoint),
            typeof(UPilotResourcesLoadAsyncTracePoint), typeof(UPilotResourcesUnloadAssetTracePoint),
            typeof(UPilotResourcesUnloadUnusedAssetsTracePoint), typeof(UPilotSceneLoadTracePoint),
            typeof(UPilotSceneLoadAsyncTracePoint), typeof(UPilotSceneUnloadAsyncTracePoint),
            typeof(UPilotSceneLoadedTracePoint), typeof(UPilotSceneUnloadedTracePoint),
            typeof(UPilotSceneActiveChangedTracePoint), typeof(UPilotBundleLoadFileTracePoint),
            typeof(UPilotBundleLoadFileAsyncTracePoint), typeof(UPilotBundleLoadMemoryTracePoint),
            typeof(UPilotBundleLoadMemoryAsyncTracePoint), typeof(UPilotBundleLoadStreamTracePoint),
            typeof(UPilotBundleLoadStreamAsyncTracePoint), typeof(UPilotBundleLoadAssetTracePoint),
            typeof(UPilotBundleLoadAssetAsyncTracePoint), typeof(UPilotBundleUnloadTracePoint),
            typeof(UPilotBundleUnloadAsyncTracePoint),
        };

        [Test]
        public void DiagnosticPointsInstallAndReleaseOwnedProvidersWithoutInvokingBusinessApis()
        {
            string project = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/').TrimEnd('/');
            Assert.That(project, Is.EqualTo("D:/upilot/Tests~/UPilotTest").IgnoreCase,
                "This physical installation matrix is restricted to the canonical acceptance project.");
            Assert.That(EditorApplication.isCompiling || EditorApplication.isUpdating ||
                EditorApplication.isPlayingOrWillChangePlaymode, Is.False,
                "Physical installation requires stable EditMode.");
            Assert.That(ProviderTypes.Length, Is.EqualTo(31));
            var registry = UPilotMonoHookRegistry.Instance;
            var registered = registry.Points.Where(value => value.Provider != null)
                .Select(value => new RegisteredState { Id = value.Definition.Id, Provider = value.Provider,
                    Installed = value.Provider.IsInstalled }).ToArray();
            var report = new InstallationReport
            {
                generatedAtUtc = DateTime.UtcNow.ToString("O"), projectPath = project,
                unityVersion = Application.unityVersion, expectedPointCount = 31,
            };
            var failures = new List<string>();
            var settings = UPilotTracerSettings.instance;
            string snapshot = EditorJsonUtility.ToJson(settings);
            try
            {
                settings.logEventsToConsole = false;
                settings.stackTraceCaptureMode = UPilotStackTraceCaptureMode.Disabled;
                UPilotTraceRuntime.RefreshSettingsSnapshot();
                foreach (var type in ProviderTypes)
                    CheckOwnedProvider(type, registry, report.points, failures);
                foreach (var previous in registered)
                    if (previous.Provider.IsInstalled != previous.Installed)
                        failures.Add(previous.Id + ": existing Registry provider installation changed.");
            }
            finally
            {
                EditorJsonUtility.FromJsonOverwrite(snapshot, settings);
                UPilotTraceRuntime.RefreshSettingsSnapshot();
                report.pointCount = report.points.Count;
                report.failures = failures.ToArray();
                report.testStatus = failures.Count == 0 && report.pointCount == 31 ? "passed" : "failed";
                string path = Path.Combine(project, "Logs", "UPilot", "Reports", "TracerImplementation", "point-installation.json");
                Directory.CreateDirectory(Path.GetDirectoryName(path));
                File.WriteAllText(path, JsonUtility.ToJson(report, true), new UTF8Encoding(false));
                TestContext.Progress.WriteLine("Point installation report: " + path);
            }
            Assert.That(report.pointCount, Is.EqualTo(31));
            Assert.That(failures, Is.Empty, string.Join("\n", failures));
        }

        private static void CheckOwnedProvider(Type type, UPilotMonoHookRegistry registry,
            List<PointResult> rows, List<string> failures)
        {
            var attribute = type.GetCustomAttribute<UPilotMonoHookPointAttribute>(false);
            var row = new PointResult { pointId = attribute?.Id ?? type.FullName, providerType = type.FullName };
            rows.Add(row);
            var factory = new OwnedFactory();
            var context = new UPilotMonoHookContext(factory, new UPilotMonoHookEventSink(), Application.unityVersion);
            IUPilotMonoHookPointProvider provider = null;
            try
            {
                provider = (IUPilotMonoHookPointProvider)Activator.CreateInstance(type, true);
                if (provider is IUPilotMonoHookExecutionPolicyProvider policy)
                {
                    policy.ExecutionMode = UPilotMonoHookExecutionMode.PassThrough;
                    if (!policy.GuaranteesPassThrough || policy.SupportsInterception)
                        Fail(row, failures, "Diagnostic provider must guarantee PassThrough and reject interception.");
                }
                else Fail(row, failures, "Missing execution policy.");

                var support = provider.CheckSupport(context);
                row.supported = support != null && support.IsSupported;
                row.supportReason = support?.Message ?? "CheckSupport returned null.";
                row.occupied = registry.Find(row.pointId)?.Provider?.IsInstalled == true;
                if (row.occupied)
                {
                    row.status = "unsupported";
                    row.reason = "occupied: the existing Registry provider is installed and was left untouched.";
                    return;
                }
                if (!row.supported)
                {
                    row.status = "unsupported";
                    row.reason = row.supportReason;
                    if (support == null || string.IsNullOrWhiteSpace(row.reason))
                        Fail(row, failures, "Unsupported point must provide a reason.");
                    return;
                }

                row.installAttempted = true;
                var installed = provider.Install(context);
                row.installResult = installed?.Status.ToString() ?? "null";
                row.reason = installed?.Message ?? "Install returned null.";
                row.installedBeforeCleanup = provider.IsInstalled;
                row.physicalHookCount = factory.InstalledCount;
                var coverage = (provider as IUPilotMonoHookCoverageProvider)?.Coverage;
                row.status = coverage?.IsPartial == true ? "partial" : "installed";
                if (installed == null || !installed.Success || !provider.IsInstalled)
                    Fail(row, failures, "CheckSupport succeeded but Install did not produce an installed provider: " + row.reason);
                if (provider is UPilotTraceMethodPointBase)
                {
                    if (coverage == null || coverage.InstalledCount <= 0)
                        Fail(row, failures, "Method provider has no installed coverage evidence.");
                    else
                    {
                        if (coverage.InstalledCount != factory.InstalledCount)
                            Fail(row, failures, "Coverage installed count differs from the owned live handles.");
                        if (coverage.FailedCount > 0)
                            Fail(row, failures, "Physical installation contains failed targets: " + coverage.BuildSummary());
                        int entryCount = coverage.Entries.Count(entry => entry.Status == "Installed");
                        if (entryCount != factory.InstalledCount)
                            Fail(row, failures, "Coverage installed entries differ from the owned live handles.");
                    }
                }
            }
            catch (Exception error)
            {
                Fail(row, failures, error.ToString());
                UnityEngine.Debug.LogException(error);
            }
            finally
            {
                CaptureCoverage(row, provider);
                if (provider != null)
                {
                    try
                    {
                        var cleanup = provider.Uninstall(context);
                        row.uninstallResult = cleanup?.Status.ToString() ?? "null";
                        if (cleanup == null || !cleanup.Success || provider.IsInstalled)
                            Fail(row, failures, "Owned provider cleanup failed: " + cleanup?.Message);
                    }
                    catch (Exception error)
                    {
                        Fail(row, failures, "Owned provider cleanup threw: " + error);
                        UnityEngine.Debug.LogException(error);
                    }
                }
                factory.Cleanup(row, failures);
                row.installedAfterCleanup = provider?.IsInstalled == true;
                row.remainingPhysicalHooks = factory.InstalledCount;
                if (row.remainingPhysicalHooks != 0 || row.installedAfterCleanup)
                    Fail(row, failures, "Owned installation remains active after cleanup.");
                if (row.failures.Count > 0) row.status = "failed";
            }
        }

        private static void CaptureCoverage(PointResult row, IUPilotMonoHookPointProvider provider)
        {
            var coverage = (provider as IUPilotMonoHookCoverageProvider)?.Coverage;
            row.coverageAvailable = coverage != null;
            row.observationKind = provider is UPilotTraceMethodPointBase ? "physicalMethodHook" : "officialEventSubscription";
            if (coverage == null) return;
            row.candidateCount = coverage.CandidateCount;
            row.installedCount = coverage.InstalledCount;
            row.skippedCount = coverage.SkippedCount;
            row.failedCount = coverage.FailedCount;
            row.entries = coverage.Entries.Select(value => new Entry
            {
                targetType = value.TargetTypeName, declaringType = value.DeclaringTypeName,
                methodSignature = value.MethodSignature, targetMethodId = value.TargetMethodId,
                status = value.Status, reason = value.Reason, trampolineKey = value.TrampolineKey,
            }).ToArray();
        }

        private static void Fail(PointResult row, List<string> failures, string reason)
        {
            row.status = "failed";
            row.failures.Add(reason);
            failures.Add(row.pointId + ": " + reason);
        }

        private sealed class OwnedFactory : IUPilotMonoHookFactory
        {
            private readonly UPilotMonoHookFactory _real = new UPilotMonoHookFactory();
            private readonly List<IUPilotMonoHookHandle> _handles = new List<IUPilotMonoHookHandle>();
            internal int InstalledCount => _handles.Count(value => value.IsInstalled);
            public IUPilotMonoHookHandle Install(MethodBase target, MethodInfo replacement, MethodInfo proxy, string ownerId)
            {
                var handle = _real.Install(target, replacement, proxy, ownerId);
                _handles.Add(handle);
                return handle;
            }
            internal void Cleanup(PointResult row, List<string> failures)
            {
                for (int index = _handles.Count - 1; index >= 0; index--)
                {
                    if (!_handles[index].IsInstalled) continue;
                    try { _handles[index].Uninstall(); }
                    catch (Exception error)
                    {
                        Fail(row, failures, "Owned handle cleanup threw: " + error);
                        UnityEngine.Debug.LogException(error);
                    }
                }
            }
        }

        private sealed class RegisteredState
        {
            internal string Id;
            internal IUPilotMonoHookPointProvider Provider;
            internal bool Installed;
        }

        [Serializable]
        private sealed class InstallationReport
        {
            public string generatedAtUtc, projectPath, unityVersion, testStatus;
            public int expectedPointCount, pointCount;
            public string[] failures;
            public List<PointResult> points = new List<PointResult>();
        }

        [Serializable]
        private sealed class PointResult
        {
            public string pointId, providerType, status, reason, supportReason, installResult, uninstallResult, observationKind;
            public bool supported, occupied, installAttempted, installedBeforeCleanup, installedAfterCleanup, coverageAvailable;
            public int physicalHookCount, remainingPhysicalHooks, candidateCount, installedCount, skippedCount, failedCount;
            public Entry[] entries = Array.Empty<Entry>();
            public List<string> failures = new List<string>();
        }

        [Serializable]
        private sealed class Entry
        {
            public string targetType, declaringType, methodSignature, targetMethodId, status, reason, trampolineKey;
        }
    }
}
