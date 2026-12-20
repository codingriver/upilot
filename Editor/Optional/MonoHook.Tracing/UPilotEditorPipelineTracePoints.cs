// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using UnityEditor;
using UnityEditor.Build.Reporting;
using UnityEditor.Compilation;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal static class UPilotEditorPipelineTraceEvents
    {
        internal static UPilotMonoHookEvent Create(string pointId, string method, string phase)
        {
            return new UPilotMonoHookEvent
            {
                pointId = pointId,
                kind = pointId,
                methodSignature = method,
                phase = phase,
                observationSource = "event",
                causality = "unmatched",
                eventSource = EditorApplication.isPlaying ? "PlayMode" : "EditMode",
            };
        }

        internal static void Publish(IUPilotMonoHookEventSink sink, UPilotMonoHookEvent value)
        {
            if (sink == null) return;
            try { sink.Publish(value); }
            catch (Exception error)
            {
                UPilotTraceScope.ReportFailure("publish editor pipeline " + value.pointId, error);
            }
        }

        internal static void Observe(string operation, Action observation)
        {
            try { observation(); }
            catch (Exception error) { UPilotTraceScope.ReportFailure(operation, error); }
        }

        internal static double ElapsedMilliseconds(long startedTimestamp) =>
            Math.Max(0, Stopwatch.GetTimestamp() - startedTimestamp) * 1000d / Stopwatch.Frequency;
    }

    [UPilotMonoHookPoint(Id, "编译与程序集", "editorPipeline",
        CategoryDisplayName = "编译与构建", CategoryOrder = 600, Order = 10, DefaultEnabled = false)]
    internal sealed class UPilotCompilationTracePoint : UPilotMonoHookPointBase,
        IUPilotMonoHookExecutionPolicyProvider
    {
        internal const string Id = "editor.compilation";
        private const int MaximumTrackedAssemblies = 256;
        private const int MaximumDiagnostics = 64;
        private const int MaximumDiagnosticMessageCharacters = 4096;
        private const int MaximumDiagnosticPathCharacters = 1024;
        private readonly Dictionary<string, long> _assemblyStarts = new Dictionary<string, long>(StringComparer.Ordinal);
        private IUPilotMonoHookEventSink _sink;
        public bool GuaranteesPassThrough => true;
        public bool SupportsInterception => false;
        public UPilotMonoHookExecutionMode ExecutionMode { get; set; } = UPilotMonoHookExecutionMode.PassThrough;

        protected override void InstallCore(UPilotMonoHookContext context)
        {
            _sink = context.EventSink;
            UPilotCompileService.CommittedStateObserved += OnCommittedCompileState;
            CompilationPipeline.compilationStarted += OnCompilationStarted;
            CompilationPipeline.compilationFinished += OnCompilationFinished;
#pragma warning disable CS0618 // Observation interval only; never treated as actual compiler duration.
            CompilationPipeline.assemblyCompilationStarted += OnAssemblyStarted;
#pragma warning restore CS0618
            CompilationPipeline.assemblyCompilationFinished += OnAssemblyFinished;
            CompilationPipeline.assemblyCompilationNotRequired += OnAssemblyNotRequired;
        }

        protected override void UninstallCore(UPilotMonoHookContext context)
        {
            UPilotCompileService.CommittedStateObserved -= OnCommittedCompileState;
            CompilationPipeline.compilationStarted -= OnCompilationStarted;
            CompilationPipeline.compilationFinished -= OnCompilationFinished;
#pragma warning disable CS0618
            CompilationPipeline.assemblyCompilationStarted -= OnAssemblyStarted;
#pragma warning restore CS0618
            CompilationPipeline.assemblyCompilationFinished -= OnAssemblyFinished;
            CompilationPipeline.assemblyCompilationNotRequired -= OnAssemblyNotRequired;
            foreach (var pending in _assemblyStarts)
            {
                var value = UPilotEditorPipelineTraceEvents.Create(Id,
                    "CompilationPipeline.assemblyCompilationFinished", "interrupted");
                value.assetPath = pending.Key;
                value.result = "unobserved";
                value.afterValue = JsonUtility.ToJson(new AssemblyDetails
                {
                    assemblyPath = pending.Key, startTracked = true, intervalKnown = true,
                    observedIntervalMilliseconds = UPilotEditorPipelineTraceEvents.ElapsedMilliseconds(pending.Value),
                    note = "程序集完成回调未被观察；此值仅为观察区间，观察器已卸载。",
                });
                UPilotEditorPipelineTraceEvents.Publish(_sink, value);
            }
            _assemblyStarts.Clear();
            _sink = null;
        }

        private void OnCommittedCompileState(UPilotCompileCommittedObservation observation) =>
            UPilotEditorPipelineTraceEvents.Observe("committed compile trace", () =>
                UPilotEditorPipelineTraceEvents.Publish(_sink, CreateCommittedEvent(observation)));

        private void OnCompilationStarted(object context) => ObservePipeline(context, "compilationStarted", "started");
        private void OnCompilationFinished(object context) => ObservePipeline(context, "compilationFinished", "finished");

        private void ObservePipeline(object context, string method, string phase) =>
            UPilotEditorPipelineTraceEvents.Observe("CompilationPipeline." + method, () =>
            {
                var value = UPilotEditorPipelineTraceEvents.Create(Id, "CompilationPipeline." + method, phase);
                value.result = "observed";
                value.afterValue = JsonUtility.ToJson(new PipelineDetails
                {
                    contextType = context?.GetType().FullName,
                    note = "Unity 公共流水线事件；不代表编译错误验证完成。",
                });
                UPilotEditorPipelineTraceEvents.Publish(_sink, value);
            });

        internal static UPilotMonoHookEvent CreateCommittedEvent(UPilotCompileCommittedObservation observation)
        {
            if (observation == null) throw new ArgumentNullException(nameof(observation));
            var value = UPilotEditorPipelineTraceEvents.Create(Id,
                "UPilotCompileService." + observation.Transition, observation.Phase);
            value.targetType = typeof(UPilotCompileService).FullName;
            value.componentType = value.targetType;
            value.compileOperationId = observation.CompileOperationId;
            value.reloadId = observation.ReloadId;
            value.timestampUtc = observation.ObservedAt > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(observation.ObservedAt).UtcDateTime.ToString("O") : null;
            value.result = observation.Terminal
                ? observation.Phase
                : observation.VerificationPending ? "pending" : "observed";
            value.afterValue = JsonUtility.ToJson(new CompileDetails
            {
                transition = observation.Transition,
                phase = observation.Phase,
                status = observation.Status,
                compileOperationId = observation.CompileOperationId,
                requestId = observation.RequestId,
                writeBatchId = observation.WriteBatchId,
                reloadId = observation.ReloadId,
                origin = observation.CompileOrigin,
                observedAt = observation.ObservedAt,
                startedAt = observation.StartedAt,
                compilerFinishedAt = observation.CompilerFinishedAt,
                verifiedAt = observation.VerifiedAt,
                evidenceRevision = observation.EvidenceRevision,
                errorCount = observation.ErrorCount,
                warningCount = observation.WarningCount,
                terminal = observation.Terminal,
                errorsVerified = observation.ErrorsVerified,
                verificationPending = observation.VerificationPending,
                persistenceVerified = observation.EvidencePersisted,
            });
            return value;
        }

        private void OnAssemblyStarted(string assembly)
        {
            UPilotEditorPipelineTraceEvents.Observe("CompilationPipeline.assemblyCompilationStarted", () =>
            {
                assembly = assembly ?? string.Empty;
                bool tracked = _assemblyStarts.Count < MaximumTrackedAssemblies && !_assemblyStarts.ContainsKey(assembly);
                if (tracked) _assemblyStarts.Add(assembly, Stopwatch.GetTimestamp());
                var value = UPilotEditorPipelineTraceEvents.Create(Id, "CompilationPipeline.assemblyCompilationStarted", "started");
                value.assetPath = assembly;
                value.result = "observed";
                value.afterValue = JsonUtility.ToJson(new AssemblyDetails
                    { assemblyPath = assembly, startTracked = tracked, compileTerminal = false });
                UPilotEditorPipelineTraceEvents.Publish(_sink, value);
            });
        }

        private void OnAssemblyFinished(string assembly, CompilerMessage[] messages)
        {
            UPilotEditorPipelineTraceEvents.Observe("CompilationPipeline.assemblyCompilationFinished", () =>
            {
                assembly = assembly ?? string.Empty;
                bool matched = _assemblyStarts.TryGetValue(assembly, out long started);
                _assemblyStarts.Remove(assembly);
                var value = UPilotEditorPipelineTraceEvents.Create(Id, "CompilationPipeline.assemblyCompilationFinished", "finished");
                value.assetPath = assembly;
                var details = new AssemblyDetails
                {
                    assemblyPath = assembly, startTracked = matched, intervalKnown = matched, compileTerminal = false,
                    observedIntervalMilliseconds = matched ? UPilotEditorPipelineTraceEvents.ElapsedMilliseconds(started) : 0,
                    note = "仅为托管事件之间的观察区间；事件与实际编译异步，不是编译器耗时。",
                    diagnosticCount = messages?.Length ?? 0,
                    diagnosticsTruncated = (messages?.Length ?? 0) > MaximumDiagnostics,
                };
                foreach (var message in messages ?? Array.Empty<CompilerMessage>())
                {
                    if (message.type == CompilerMessageType.Error) details.errorCount++;
                    else if (message.type == CompilerMessageType.Warning) details.warningCount++;
                    if (details.diagnostics.Count >= MaximumDiagnostics) continue;
                    details.diagnostics.Add(new AssemblyDiagnostic
                    {
                        type = message.type.ToString(),
                        message = BoundDiagnosticText(message.message, MaximumDiagnosticMessageCharacters),
                        file = BoundDiagnosticText(message.file, MaximumDiagnosticPathCharacters),
                        line = message.line, column = message.column,
                        messageTruncated = (message.message?.Length ?? 0) > MaximumDiagnosticMessageCharacters,
                        fileTruncated = (message.file?.Length ?? 0) > MaximumDiagnosticPathCharacters,
                    });
                }
                value.result = "observed";
                value.afterValue = JsonUtility.ToJson(details);
                UPilotEditorPipelineTraceEvents.Publish(_sink, value);
            });
        }

        private void OnAssemblyNotRequired(string assembly) =>
            UPilotEditorPipelineTraceEvents.Observe("CompilationPipeline.assemblyCompilationNotRequired", () =>
            {
                assembly = assembly ?? string.Empty;
                _assemblyStarts.Remove(assembly);
                var value = UPilotEditorPipelineTraceEvents.Create(Id, "CompilationPipeline.assemblyCompilationNotRequired", "notRequired");
                value.assetPath = assembly;
                value.result = "observed";
                value.afterValue = JsonUtility.ToJson(new AssemblyDetails
                    { assemblyPath = assembly, note = "Unity 报告此程序集不需要编译；不代表全局编译成功。" });
                UPilotEditorPipelineTraceEvents.Publish(_sink, value);
            });

        [Serializable]
        private sealed class CompileDetails
        {
            public string transition, phase, status, compileOperationId, requestId, writeBatchId, reloadId, origin;
            public long observedAt, startedAt, compilerFinishedAt, verifiedAt, evidenceRevision;
            public int errorCount, warningCount;
            public bool terminal, errorsVerified, verificationPending, persistenceVerified;
        }

        [Serializable]
        private sealed class AssemblyDetails
        {
            public string assemblyPath, note;
            public bool startTracked, intervalKnown, compileTerminal, diagnosticsTruncated;
            public double observedIntervalMilliseconds;
            public int errorCount, warningCount, diagnosticCount;
            public List<AssemblyDiagnostic> diagnostics = new List<AssemblyDiagnostic>();
        }

        [Serializable]
        private sealed class AssemblyDiagnostic
        {
            public string type, message, file;
            public int line, column;
            public bool messageTruncated, fileTruncated;
        }

        private static string BoundDiagnosticText(string text, int maximumCharacters) =>
            string.IsNullOrEmpty(text) || text.Length <= maximumCharacters ? text ?? string.Empty
                : text.Substring(0, maximumCharacters - 1) + "…";

        [Serializable]
        private sealed class PipelineDetails
        {
            public string contextType, note;
            public bool compileTerminal;
        }
    }

    [UPilotMonoHookPoint(Id, "程序集重载边界", "editorPipeline",
        CategoryDisplayName = "编译与构建", CategoryOrder = 600, Order = 20, DefaultEnabled = false)]
    internal sealed class UPilotAssemblyReloadTracePoint : UPilotMonoHookPointBase,
        IUPilotMonoHookExecutionPolicyProvider
    {
        internal const string Id = "editor.assemblyReload";
        internal const string BoundarySessionKey = "UPilot.Trace.AssemblyReload.PendingBoundary";
        private static UPilotAssemblyReloadTracePoint _active;
        private IUPilotMonoHookEventSink _sink;
        private bool _captured;
        public bool GuaranteesPassThrough => true;
        public bool SupportsInterception => false;
        public UPilotMonoHookExecutionMode ExecutionMode { get; set; } = UPilotMonoHookExecutionMode.PassThrough;

        protected override void InstallCore(UPilotMonoHookContext context)
        {
            _sink = context.EventSink;
            _captured = false;
            _active = this;
            AssemblyReloadEvents.beforeAssemblyReload += CaptureActiveBoundaryBeforeCleanup;
        }

        protected override void UninstallCore(UPilotMonoHookContext context)
        {
            AssemblyReloadEvents.beforeAssemblyReload -= CaptureActiveBoundaryBeforeCleanup;
            if (ReferenceEquals(_active, this)) _active = null;
            _sink = null;
        }

        // The common before-reload cleanup calls this before uninstalling providers.
        internal static void CaptureActiveBoundaryBeforeCleanup()
        {
            var active = _active;
            if (active == null || active._sink == null || active._captured) return;
            active._captured = true;
            try
            {
                var boundary = new ReloadBoundary
                {
                    observationId = Guid.NewGuid().ToString("N"),
                    processId = Process.GetCurrentProcess().Id,
                    oldDomainId = AppDomain.CurrentDomain.Id,
                    startedUtcMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    startedTimestamp = Stopwatch.GetTimestamp(),
                };
                SessionState.SetString(BoundarySessionKey, JsonUtility.ToJson(boundary));
                var value = CreateReloadEvent(boundary, "before");
                value.result = "observed";
                value.afterValue = JsonUtility.ToJson(new ReloadDetails
                {
                    oldDomainId = boundary.oldDomainId,
                    note = "已观察到 beforeAssemblyReload；不代表编译成功。",
                });
                UPilotEditorPipelineTraceEvents.Publish(active._sink, value);
            }
            catch (Exception error) { UPilotTraceScope.ReportFailure("capture assembly reload boundary", error); }
        }

        [InitializeOnLoadMethod]
        private static void ObservePendingBoundaryAfterReload()
        {
            UPilotEditorPipelineTraceEvents.Observe("subscribe pending assembly reload boundary", () =>
            {
                // Only finish an observation accepted in the previous domain. No provider is restored.
                if (string.IsNullOrEmpty(SessionState.GetString(BoundarySessionKey, string.Empty))) return;
                AssemblyReloadEvents.afterAssemblyReload -= CompletePendingBoundary;
                AssemblyReloadEvents.afterAssemblyReload += CompletePendingBoundary;
            });
        }

        private static void CompletePendingBoundary()
        {
            try
            {
                AssemblyReloadEvents.afterAssemblyReload -= CompletePendingBoundary;
                var json = SessionState.GetString(BoundarySessionKey, string.Empty);
                SessionState.EraseString(BoundarySessionKey);
                if (string.IsNullOrEmpty(json)) return;
                var boundary = JsonUtility.FromJson<ReloadBoundary>(json);
                if (!MatchesNewDomain(boundary, Process.GetCurrentProcess().Id, AppDomain.CurrentDomain.Id)) return;
                var value = CreateReloadEvent(boundary, "after");
                value.result = "observed";
                value.afterValue = JsonUtility.ToJson(new ReloadDetails
                {
                    oldDomainId = boundary.oldDomainId, newDomainId = AppDomain.CurrentDomain.Id, intervalKnown = true,
                    observedIntervalMilliseconds = UPilotEditorPipelineTraceEvents.ElapsedMilliseconds(boundary.startedTimestamp),
                    note = "已观察到 afterAssemblyReload；此值仅为重载边界观察区间。原观察器未恢复，不代表编译验证完成。",
                });
                UPilotEditorPipelineTraceEvents.Publish(UPilotMonoHookRegistry.Instance.Context.EventSink, value);
            }
            catch (Exception error) { UPilotTraceScope.ReportFailure("complete assembly reload boundary", error); }
        }

        internal static bool MatchesNewDomain(ReloadBoundary boundary, int processId, int domainId) =>
            boundary != null && !string.IsNullOrEmpty(boundary.observationId) && boundary.processId == processId &&
            boundary.oldDomainId != domainId && boundary.startedTimestamp > 0 && boundary.startedUtcMilliseconds > 0;

        private static UPilotMonoHookEvent CreateReloadEvent(ReloadBoundary boundary, string phase)
        {
            var value = UPilotEditorPipelineTraceEvents.Create(Id, "AssemblyReloadEvents." + phase + "AssemblyReload", phase);
            value.spanId = boundary.observationId;
            value.targetType = typeof(AssemblyReloadEvents).FullName;
            value.componentType = value.targetType;
            return value;
        }

        [Serializable]
        internal sealed class ReloadBoundary
        {
            public string observationId;
            public int processId, oldDomainId;
            public long startedUtcMilliseconds, startedTimestamp;
        }

        [Serializable]
        private sealed class ReloadDetails
        {
            public int oldDomainId, newDomainId;
            public bool intervalKnown;
            public double observedIntervalMilliseconds;
            public string note;
        }
    }

    [UPilotMonoHookPoint(Id, "BuildPlayer 与报告", "editorPipeline",
        CategoryDisplayName = "编译与构建", CategoryOrder = 600, Order = 30, DefaultEnabled = false)]
    internal sealed class UPilotBuildPlayerTracePoint : UPilotTraceMethodPointBase
    {
        internal const string Id = "editor.buildPlayer";
        internal const int MaximumBuildSteps = 64;
        private const int MaximumStepMessages = 4;
        protected override string PointId => Id;
        protected override IEnumerable<MethodInfo> GetTargets()
        {
            yield return typeof(BuildPipeline).GetMethod(nameof(BuildPipeline.BuildPlayer),
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(BuildPlayerOptions) }, null);
        }

        protected override UPilotTraceScope OnEnter(UPilotTraceInvocation invocation)
        {
            var scope = UPilotTraceScope.Begin(invocation);
            if (scope != null && invocation.Arguments.Length > 0 && invocation.Arguments[0] is BuildPlayerOptions options)
                scope.Event.beforeValue = JsonUtility.ToJson(new BuildRequestDetails
                {
                    target = options.target.ToString(), outputPath = options.locationPathName,
                    options = options.options.ToString(), sceneCount = options.scenes?.Length ?? 0,
                });
            return scope;
        }

        protected override void OnExit(UPilotTraceScope scope, UPilotTraceInvocation invocation, object result, Exception error)
        {
            if (scope != null)
            {
                try
                {
                    var details = DescribeBuildReport(result as BuildReport, error);
                    scope.Event.result = details.result;
                    scope.Event.afterValue = JsonUtility.ToJson(details);
                }
                catch (Exception traceError)
                {
                    scope.Event.result = error == null ? "unknown" : "exception";
                    scope.Event.afterValue = "无法读取构建报告；不据此推断构建结果。";
                    UPilotTraceScope.ReportFailure("read BuildPlayer report", traceError);
                }
            }
            scope?.Complete(result, error);
        }

        internal static BuildReportDetails DescribeBuildReport(BuildReport report, Exception error = null)
        {
            if (error != null) return new BuildReportDetails { result = "exception", reportAvailable = report != null };
            if (report == null) return new BuildReportDetails { result = "unknown", reportAvailable = false };
            var summary = report.summary;
            var details = new BuildReportDetails
            {
                reportAvailable = true, result = BuildResultLabel(summary.result),
                actualBuildResult = summary.result.ToString(), target = summary.platform.ToString(), outputPath = summary.outputPath,
                totalMilliseconds = summary.totalTime.TotalMilliseconds,
                totalSizeBytes = summary.totalSize.ToString(CultureInfo.InvariantCulture),
                totalErrors = summary.totalErrors, totalWarnings = summary.totalWarnings,
            };
            PopulateBuildSteps(details, report.steps);
            return details;
        }

        internal static void PopulateBuildSteps(BuildReportDetails details, BuildStep[] steps)
        {
            steps = steps ?? Array.Empty<BuildStep>();
            details.stepCount = steps.Length;
            details.stepsTruncated = steps.Length > MaximumBuildSteps;
            for (int index = 0; index < steps.Length && index < MaximumBuildSteps; index++)
            {
                var step = steps[index];
                var item = new BuildStepDetails
                {
                    name = Truncate(step.name), depth = step.depth,
                    durationMilliseconds = step.duration.TotalMilliseconds,
                    messageCount = step.messages?.Length ?? 0,
                };
                var messages = step.messages ?? Array.Empty<BuildStepMessage>();
                item.messagesTruncated = messages.Length > MaximumStepMessages;
                for (int messageIndex = 0; messageIndex < messages.Length && messageIndex < MaximumStepMessages; messageIndex++)
                    item.messages.Add(messages[messageIndex].type + ": " + Truncate(messages[messageIndex].content));
                details.steps.Add(item);
            }
        }

        internal static string BuildResultLabel(BuildResult result)
        {
            switch (result)
            {
                case BuildResult.Succeeded: return "succeeded";
                case BuildResult.Failed: return "failed";
                case BuildResult.Cancelled: return "cancelled";
                default: return "unknown";
            }
        }

        private static string Truncate(string value) => string.IsNullOrEmpty(value) || value.Length <= 256
            ? value ?? string.Empty : value.Substring(0, 255) + "…";

        [Serializable]
        private sealed class BuildRequestDetails
        {
            public string target, outputPath, options;
            public int sceneCount;
        }

        [Serializable]
        internal sealed class BuildReportDetails
        {
            public string result, actualBuildResult, target, outputPath, totalSizeBytes;
            public bool reportAvailable, stepsTruncated;
            public double totalMilliseconds;
            public int totalErrors, totalWarnings;
            public int stepCount;
            public List<BuildStepDetails> steps = new List<BuildStepDetails>();
        }

        [Serializable]
        internal sealed class BuildStepDetails
        {
            public string name;
            public int depth, messageCount;
            public double durationMilliseconds;
            public bool messagesTruncated;
            public List<string> messages = new List<string>();
        }
    }
}
