// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    // ── DTOs ────────────────────────────────────────────────────────────────────

    [Serializable] public class TestRunMessage     { public TestRunPayload payload; }
    [Serializable] public class TestRunPayload     { public string testMode = "EditMode"; public string[] testNames; public string[] fixtures; public string[] assemblies; public string[] categories; public string matchMode = "union"; public bool requireAllSelectorsMatch = true; public string expectedSelectionDomain = ""; public string expectedSelectionSnapshotId = ""; public string requestId; public string operationId; public string dirtyScenePolicy = "block"; }

    [Serializable]
    public class TestDirtyScenePayload
    {
        public string scenePath;
        public string sceneName;
        public bool isActive;
        public bool isDirty;
    }

    internal sealed class TestRunPreflightException : InvalidOperationException
    {
        internal readonly string DirtyScenePolicy;
        internal readonly TestDirtyScenePayload[] DirtyScenes;

        internal TestRunPreflightException(string dirtyScenePolicy, TestDirtyScenePayload[] dirtyScenes)
            : base("Unity tests were not started because one or more open scenes have unsaved changes.")
        {
            DirtyScenePolicy = string.IsNullOrWhiteSpace(dirtyScenePolicy) ? "block" : dirtyScenePolicy;
            DirtyScenes = dirtyScenes ?? Array.Empty<TestDirtyScenePayload>();
        }
    }

    internal sealed class TestSelectionStaleException : InvalidOperationException
    {
        internal readonly TestListResultPayload Selection;

        internal TestSelectionStaleException(string message, TestListResultPayload selection)
            : base(message)
        {
            Selection = selection;
        }
    }

    [Serializable] public class TestListMessage    { public TestListPayload payload; }
    [Serializable] public class TestListPayload    { public string testMode = "EditMode"; public string[] testNames; public string[] fixtures; public string[] assemblies; public string[] categories; public string matchMode = "union"; public bool requireAllSelectorsMatch = true; }

    [Serializable]
    public class TestLeafIdentityPayload
    {
        public string assembly;
        public string fixture;
        public string fullName;
        public string uniqueName;
        public string id;
        public string[] categories;
    }

    [Serializable]
    public class TestSelectorMatchPayload
    {
        public string kind;
        public string selector;
        public int matchedCount;
        // Suggestions are diagnostic-only.  They never broaden a selector or
        // participate in TestRunnerApi.Execute.
        public List<string> candidates = new List<string>();
    }

    [Serializable] public class TestCancelMessage  { public TestCancelPayload payload; }
    [Serializable] public class TestCancelPayload  { public string runGuid = ""; }
    [Serializable] public class TestResultsMessage { public TestResultsPayload payload; }
    [Serializable]
    public class TestResultsPayload
    {
        public string runGuid = "";
        // The Server validates its opaque cursor before passing these bounded values to Unity.
        public bool incremental;
        // Server-only negotiation; public full results remain uncompressed JSON.
        public bool acceptCompressed;
        public long afterEventSequence;
        public int expectedResultStreamVersion;
        public int eventCount = 100;
    }

    [Serializable]
    internal class TestResultTransferPayload
    {
        public string resultEncoding = "gzip+base64";
        public int uncompressedBytes;
        public string compressedResult;
    }

    [Serializable]
    public class TestResultItemPayload
    {
        // Unique leaf identity is present for both the in-flight callback table
        // and the final FlowYamlClient projection.  FullName is not sufficient for
        // parameterized leaves, and must not be used to merge callbacks.
        public string leafKey;
        public string testName;
        public string testStatus;  // Passed, Failed, Skipped, Inconclusive
        public float  duration;
        public string message;
        public string stackTrace;
    }

    [Serializable]
    public class TestRunEventPayload
    {
        public long sequence;
        public string kind;
        public string leafKey;
        public string testName;
        public string testStatus;
        public long observedAt;
    }

    [Serializable]
    public sealed class TestConsolePhasePayload
    {
        public string phase;
        public string source;
        public string captureSessionId;
        public string domain;
        public long startSequence;
        public long endSequence = -1; // inclusive; empty interval is start-1
        public long startedAt;
        public long endedAt;
        public string coverage = "pending";
        public string gapReason = "";
        public List<ConsoleLogEntry> logs = new List<ConsoleLogEntry>();
        public TestConsolePhasePayload Copy() => (TestConsolePhasePayload)MemberwiseClone();
    }

    [Serializable]
    public class TestRunResultPayload : ISerializationCallbackReceiver
    {
        public string serviceLifecycleId;
        public int resultStreamVersion = 1;
        public long nextEventSequence;
        public long earliestEventSequence = 1;
        public long lastDeliveredEventSequence;
        public bool cursorAccepted;
        public bool eventsTruncated;
        public List<TestRunEventPayload> events = new List<TestRunEventPayload>();
        public PlayModeTransitionRecord playModeTransition;
        public string status;  // started, running, cancel_requested, cleanup, completed, no_tests, failed, aborted
        public string phase;
        public string testMode;
        public string runGuid;
        public string runAdmissionId; // Durable ownership before UTF supplies runGuid.
        public FlowTestRunOwner flowOwner; // Original Flow resource receipt; never a second runner authority.
        public string flowCancelTicketId, flowReleaseTicketId;
        public bool flowReleaseDispatched;
        public bool runnerStartAttempted;
        public string originatingRequestId;
        public string originatingCommandId;
        public string operationId;
        public string currentTest;
        public long   startedAt;
        public long   lastProgressAt;
        public bool   isRunning;
        public bool   cancelRequested;
        public bool   cancelAccepted;
        public int    cancelAttemptCount;
        public long   stopRequestedAt;
        public long   stoppingAt;
        public long   cleanupStartedAt;
        public long   endedAt;
        public bool   cleanupPending;
        public bool   forceStopAttempted;
        public bool   forceStopSucceeded;
        public string forceStopError;
        public List<string> cleanupErrors = new List<string>();
        public List<string> cleanupErrorHistory = new List<string>();
        public long cleanupAttemptDeadlineAt;
        // Positive evidence, not inferred from managed references disappearing on Reload.
        public bool cleanupResourcesReleased;
        public List<string> unresolvedResources = new List<string>();
        public int    total;
        public int    passed;
        public int    failed;
        public int    skipped;
        public int    completedLeafCount;
        public int    passedSoFar;
        public int    failedSoFar;
        public int    skippedSoFar;
        public string lastCompletedTest;
        public string firstFailure;
        public bool   intermediate = true;
        public bool   noTests;
        public string discoveryStatus;
        public string selectionDomain;
        public string selectionSnapshotId;
        public string expectedSelectionDomain;
        public string expectedSelectionSnapshotId;
        public int    discoveredCount;
        public int    matchedCount;
        public List<TestSelectorMatchPayload> selectors = new List<TestSelectorMatchPayload>();
        public int    discoveredAssemblyCount;
        public List<string> discoveredAssemblies = new List<string>();
        public string outcomeStatus;
        public string cleanupStatus;
        public bool   cleanupSucceeded;
        public bool   resultAuthoritative;
        public string terminalReason;
        public long   firstProgressDeadlineAt;
        public bool   firstProgressObserved;
        public bool   suspectedStuck;
        public string watchdogState;
        public string failureSignature;
        public string nextAction;
        public long snapshotSequence;
        public string persistenceError;
        public string cancelBinding;
        public string runnerState = "unknown";
        public string recoveryDiagnostic;
        public string callbackDomain;
        public List<TestConsolePhasePayload> consolePhases = new List<TestConsolePhasePayload>();
        public TestRunDisposition disposition;
        public bool terminal; // Published only after cleanup and durable finalization (or a no-run result).
        public string[] selectedLeafIdentities;
        public List<TestResultItemPayload> results = new List<TestResultItemPayload>();

        public void OnBeforeSerialize() { }
        public void OnAfterDeserialize()
        {
            if (disposition != null && !disposition.HasEvidence) disposition = null;
            if (flowOwner != null && !flowOwner.HasEvidence) flowOwner = null;
        }

        internal TestRunResultPayload ShallowCopyForPersistence()
        {
            var copy = (TestRunResultPayload)MemberwiseClone();
            copy.consolePhases = (consolePhases ?? new List<TestConsolePhasePayload>()).Select(p => p.Copy()).ToList();
            copy.cleanupErrors = new List<string>(cleanupErrors ?? new List<string>());
            copy.cleanupErrorHistory = new List<string>(cleanupErrorHistory ?? new List<string>());
            copy.unresolvedResources = new List<string>(unresolvedResources ?? new List<string>());
            return copy;
        }
    }

    [Serializable]
    public class TestListResultPayload
    {
        public string matchMode = "union";
        public bool requireAllSelectorsMatch = true;
        public bool selectionValid = true;
        public bool runnerStartAttempted;
        public string selectionDomain;
        public string selectionSnapshotId;
        public List<TestLeafIdentityPayload> selectedTests = new List<TestLeafIdentityPayload>();
        // Discovery-local optimization only. Persisted/wire selections retain exact leaves.
        [NonSerialized] internal Dictionary<string, string[]> runnerTestNames;
        [NonSerialized] internal string runnerSelectionSnapshotId;
        public string testMode;
        public string discoveryStatus;
        public int discoveredCount;
        public int matchedCount;
        public int assemblyCount;
        public List<string> assemblies = new List<string>();
        public List<string> tests = new List<string>();
        public List<TestSelectorMatchPayload> selectors = new List<TestSelectorMatchPayload>();
        public List<TestSelectorMatchPayload> unmatchedSelectors = new List<TestSelectorMatchPayload>();
        public List<TestSelectorMatchPayload> duplicateSelectors = new List<TestSelectorMatchPayload>();
    }

    // ── Service ─────────────────────────────────────────────────────────────────

    public partial class UPilotTestService
    {
        public static UPilotTestService Instance { get; private set; }

        private UPilotBridge _bridge;
        private TestRunResultPayload _lastResults;
        private volatile bool _isRunning;
        public bool IsRunning => _isRunning;

        // Unlike GetStatusSnapshot, this read does not refresh or rewrite resource evidence.
        internal string[] ObserveActiveWork()
        {
            bool resources = _isRunning || HasPendingFlowAdmission || !ReferenceEquals(_flowDiscoveryApi, null) || _cleanupScheduled || _cleanupOwnershipUnknown ||
                _editorCleanupPending || !ReferenceEquals(_activeApi, null) || _activeCallback != null ||
                !string.IsNullOrEmpty(_activeRunGuid) || !string.IsNullOrEmpty(_recoveryStorageError) ||
                _lastResults?.cleanupPending == true || _lastResults?.status == "unconfirmed" ||
                (_lastResults != null && !_lastResults.terminal && IsNonTerminal(_lastResults.status));
            return resources ? new[] { _flowAdmissionCandidate?.runGuid ?? _activeRunGuid ?? _lastResults?.runGuid ?? "test-resources" } : Array.Empty<string>();
        }
        private UnityEngine.Object _activeApi;
        private object _activeCallback;
        private string _activeRunGuid;
        private string _pendingTerminalStatus;
        private bool _cleanupScheduled;
        private bool _cleanupOwnershipUnknown;
        private const long CleanupAttemptBudgetMs = 30000;
        private long _forceStopDeadline;
        private bool _forceStopRequested;
        private long _recoveryDeadline;
        private int _recoveryInactiveObservations;
        private long _nextRecoveryProbeAt;
        private const long FirstProgressTimeoutMs = 15000;
        private static bool s_recoveryCallbackAttached;
        private Type _cancelApiType;
        private MethodInfo _cancelMethod;
        private static readonly string CallbackDomain = Guid.NewGuid().ToString("N");
        private const long InitialCleanupProbeDelayMs = 100;
        private const long MaximumCleanupProbeDelayMs = 2000;
        private long _nextCleanupProbeAt;
        private long _cleanupProbeDelayMs = InitialCleanupProbeDelayMs;
        private volatile bool _editorCleanupPending;
        internal Func<Type, UPilotTestRunnerAdapter> RunnerAdapterResolverForTests;
        internal Action<MethodInfo, Type, object> CallbackUnregisterInvokerForTests;
        internal Action<UnityEngine.Object> ApiDestroyerForTests;
        internal Action<TestRunResultPayload, bool, bool> SnapshotSaverForTests;
        internal string PersistenceDirectoryForTests;
        internal Action<string, Exception> FailureDiagnosticForTests;
        private string _recoveryStorageError;
        private string RunPersistenceDirectory => PersistenceDirectoryForTests ?? PersistenceDirectory;

        private static string PersistenceDirectory => UPilotStateLayout.PathFor(UPilotOutputPaths.TestState);
        private string ActiveRunPointerPath => Path.Combine(RunPersistenceDirectory, UPilotOutputPaths.Files.ActiveRun);
        private string LastRunPointerPath => Path.Combine(RunPersistenceDirectory, UPilotOutputPaths.Files.LastRun);

        [InitializeOnLoadMethod]
        private static void BootstrapPersistedRunRecovery()
        {
            string processRole = UPilotBridge.DetermineProcessRole();
            if (!UPilotBridge.IsMainEditorProcess(processRole))
            {
                UPilotEditorProcess.LogAuxiliaryStartup(
                    $"[UPilotTestService] Persisted test run recovery skipped for auxiliary Unity process role '{processRole}'.");
                return;
            }

            // The bridge is initialized later than Unity Test Framework's post-PlayMode
            // resume path. Reattach during editor assembly initialization so a short test
            // cannot finish before the MCP-facing service has been constructed.
            if (Instance == null)
                _ = new UPilotTestService(null);
        }

        public UPilotTestService(UPilotBridge bridge)
        {
            _bridge = bridge;
            Instance = this;
            RecoverPersistedState();
            if (_isRunning && CanReattachPersistedRun() && !s_recoveryCallbackAttached)
                EditorApplication.update += ReattachPersistedRun;
        }

        internal static UPilotTestService AttachBridge(UPilotBridge bridge)
        {
            var service = Instance ?? new UPilotTestService(bridge);
            service._bridge = bridge;
            return service;
        }

        public TestRunResultPayload GetStatusSnapshot()
        {
            return SnapshotStatus();
        }

        // Read-only preflight for an explicit GUI native-host launch. The host still owns
        // its real TestRunnerApi receipt; this does not create another test-service run.
        public void RequireIdleNativeRunnerForFlow()
        {
            if (_isRunning || HasPendingFlowAdmission) throw new InvalidOperationException("A test run is already in progress.");
            RequireNativeRunnerAdmission(FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi")
                ?? throw new InvalidOperationException("TestRunnerApi is unavailable."));
        }

        public TestRunResultPayload CancelActiveRun(string runGuid = "")
        {
            string knownRunGuid = _activeRunGuid ?? _lastResults?.runGuid;
            if (!string.IsNullOrWhiteSpace(runGuid)
                && !string.Equals(runGuid, knownRunGuid, StringComparison.Ordinal))
                throw new InvalidOperationException($"Active test run does not match runGuid: {runGuid}");
            RequestCancel(force: false);
            return SnapshotStatus();
        }

        public TestRunResultPayload ForceResetActiveRun()
        {
            RequestCancel(force: true);
            return SnapshotStatus();
        }

        public TestRunResultPayload ForceCleanupActiveRun(string runGuid = "")
        {
            string knownRunGuid = _activeRunGuid ?? _lastResults?.runGuid;
            if (!string.IsNullOrWhiteSpace(runGuid)
                && !string.Equals(runGuid, knownRunGuid, StringComparison.Ordinal))
                throw new InvalidOperationException($"Active test run does not match runGuid: {runGuid}");
            RequestCancel(force: true);
            return SnapshotStatus();
        }

        public void RegisterCommands()
        {
            _bridge.Router.Register("test.run",     HandleRunAsync);
            _bridge.Router.Register("test.status",  HandleStatusAsync);
            _bridge.Router.Register("test.cancel",  HandleCancelAsync);
            _bridge.Router.Register("test.force_cleanup", HandleForceCleanupAsync);
            _bridge.Router.Register("test.results", HandleResultsAsync);
            _bridge.Router.Register("test.list",    HandleListAsync);
            RegisterDispositionCommands();
        }

        // ── test.run ────────────────────────────────────────────────────────────

        private async Task HandleRunAsync(string id, string json, CancellationToken token)
        {
            var opCtx = UPilotOperationTracker.Instance.GetContext(id);
            var msg = JsonUtility.FromJson<TestRunMessage>(json);
            var p   = msg?.payload ?? new TestRunPayload();

            if (_isRunning || HasPendingFlowAdmission)
            {
                await _bridge.SendErrorAsync(id, "TEST_ALREADY_RUNNING", "A test run is already in progress.", token, "test.run");
                return;
            }

            string mode = NormalizeTestMode(p.testMode);
            TestListResultPayload selection = null;
            try
            {
                RequireCurrentSelectorPayload<TestRunPayload>(json);
                ValidateExpectedSelectionIdentity(p.expectedSelectionDomain, p.expectedSelectionSnapshotId);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "TEST_SELECTORS_INVALID", ex.Message, token, "test.run", errorDetail: null, exception: ex);
                return;
            }
            {
                try
                {
                    selection = await DiscoverTestsAsync(id, mode, p.testNames, p.fixtures, p.assemblies, p.categories, p.matchMode, p.requireAllSelectorsMatch);
                }
                catch (Exception ex)
                {
                    await _bridge.SendErrorAsync(id, "TEST_SELECTORS_INVALID", ex.Message, token, "test.run", errorDetail: null, exception: ex);
                    return;
                }
                if (p.requireAllSelectorsMatch && !selection.selectionValid)
                {
                    await _bridge.SendErrorAsync(id, "TEST_SELECTOR_UNMATCHED", "One or more requested test selectors did not match discovery.", token, "test.run",
                        new ErrorDetailPayload
                        {
                            stage = "selection", runnerStartAttempted = false,
                            nextAction = "Call unity_test_list with the same selectors and choose exact discovered values before retrying.",
                            selection = selection,
                        });
                    return;
                }
                if (!SelectionSnapshotMatches(selection, p.expectedSelectionDomain, p.expectedSelectionSnapshotId))
                {
                    await SendSelectionStaleErrorAsync(id, selection, token);
                    return;
                }
                if (selection.matchedCount == 0)
                {
                    await _bridge.SendResultAsync(id, "test.run", new TestRunResultPayload
                    {
                        status = "no_tests", phase = "no_tests", testMode = mode, noTests = true, terminal = true,
                        discoveryStatus = selection.discoveryStatus, selectors = selection.selectors,
                        discoveredCount = selection.discoveredCount, matchedCount = 0,
                        cleanupStatus = "completed", cleanupSucceeded = true,
                        resultAuthoritative = true,
                        terminalReason = "No selector matched; TestRunnerApi.Execute was not called.",
                    }, token);
                    return;
                }
            }
            if (HasExpectedSelectionIdentity(p.expectedSelectionDomain, p.expectedSelectionSnapshotId) && selection == null)
            {
                await SendSelectionStaleErrorAsync(id, CreateUnavailableSelection(mode), token,
                    "No current selection snapshot is available for this run; TestRunnerApi.Execute was not called.");
                return;
            }

            UPilotAutomationAuthorizationConfig admissionAuthorization;
            try
            {
                admissionAuthorization = await EnsureCleanScenesBeforeRunnerAsync(id, p.dirtyScenePolicy);
            }
            catch (ScenePolicyAuthorizationException ex)
            {
                await SendScenePolicyAuthorizationErrorAsync(id, ex, selection, token);
                return;
            }
            catch (ScenePreparationException ex)
            {
                await _bridge.SendErrorAsync(id, "TEST_RUN_FAILED", ex.Message, token, "test.run",
                    UPilotSceneService.CreatePreparationErrorDetail(ex), exception: ex);
                return;
            }
            catch (TestRunPreflightException ex)
            {
                await SendDirtyScenePreflightErrorAsync(id, ex, token);
                return;
            }
            opCtx?.Step("准备运行测试", $"mode={mode} selected={selection?.matchedCount}");

            var tcs = new TaskCompletionSource<TestRunResultPayload>();
            _bridge.EnqueueTracked(id, () =>
            {
                if (_isRunning || HasPendingFlowAdmission)
                {
                    tcs.TrySetException(new InvalidOperationException("A test run is already in progress."));
                    return;
                }
                try
                {
                    var finalPreparation = UPilotSceneService.PrepareForAutomation(p.dirtyScenePolicy, admissionAuthorization);
                    EnsureCleanScenesBeforeRunner(finalPreparation.remainingDirtyScenes, p.dirtyScenePolicy);
                    if (!RunSelectionMatches(selection, p.expectedSelectionDomain, p.expectedSelectionSnapshotId))
                        throw new TestSelectionStaleException(
                            "The selection changed before TestRunnerApi.Execute; TestRunnerApi.Execute was not called.", selection);
                    // A native runner already executing a NUnit fixture cannot recursively
                    // start a second UTF job through Flow or the public test facade.
                    Type apiType;
                    try
                    {
                        apiType = FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
                        if (apiType == null)
                            throw new Exception("TestRunnerApi not found. Ensure Test Framework package is installed.");
                        RequireNativeRunnerAdmission(apiType);
                    }
                    catch (Exception error) { throw new TestNativeAdmissionPreflightException(error); }
                    long startedAt = NowMs();
                    var admission = new TestRunResultPayload
                    {
                        serviceLifecycleId = UPilotServiceLifetime.Id,
                        testMode = mode,
                        status = "started",
                        phase = "starting",
                        startedAt = startedAt,
                        lastProgressAt = startedAt,
                        isRunning = true,
                        firstProgressDeadlineAt = startedAt + FirstProgressTimeoutMs,
                        firstProgressObserved = false,
                        watchdogState = "waiting_first_progress",
                        cleanupStatus = "not_started",
                        outcomeStatus = "pending",
                        resultAuthoritative = false,
                        callbackDomain = CallbackDomain,
                        selectionDomain = selection?.selectionDomain ?? string.Empty,
                        selectionSnapshotId = selection?.selectionSnapshotId ?? string.Empty,
                        expectedSelectionDomain = p.expectedSelectionDomain ?? string.Empty,
                        expectedSelectionSnapshotId = p.expectedSelectionSnapshotId ?? string.Empty,
                        selectedLeafIdentities = selection?.selectedTests.Select(test => test.uniqueName).ToArray(),
                        discoveredCount = selection?.discoveredCount ?? 0,
                        matchedCount = selection?.matchedCount ?? 0,
                        selectors = selection?.selectors ?? new List<TestSelectorMatchPayload>(),
                    };
                    AdmitRun(admission);

                    var preparedRunner = PrepareOfficialRunner(mode, p, selection, null);
                    var api = preparedRunner.Api;
                    var executeMethod = preparedRunner.Execute;
                    var execSettings = preparedRunner.Settings;

                    _lastResults.originatingRequestId = p.requestId ?? id;
                    _lastResults.originatingCommandId = id;
                    _lastResults.operationId = p.operationId ?? "";
                    if (string.Equals(_lastResults.testMode, "PlayMode", StringComparison.OrdinalIgnoreCase))
                        UPilotPlayModeTransitions.RegisterIntent("testFramework", "play",
                            _lastResults.originatingRequestId, id, _lastResults.operationId, "unity_test_run");
                    _lastResults.runnerStartAttempted = true;
                    _lastResults.phase = "starting";
                    // Strict pre-start commit: recovery must know an interruption may have
                    // scheduled a runner whose official GUID has not yet been committed.
                    SaveSnapshot(_lastResults, active: true, clearActive: false);
                    _activeRunGuid = ExecuteOfficialRunOnce(api, executeMethod, execSettings, _lastResults, () => {
                        if (!_isRunning || _lastResults.serviceLifecycleId != UPilotServiceLifetime.Id)
                            throw new InvalidOperationException("TEST_ORIGINAL_ADMISSION_REVOKED");
                    });
                    _lastResults.runGuid = _activeRunGuid;
                    if (_activeCallback is TestCallbackProxy proxy) proxy.BindRun(_activeRunGuid);
                    UPilotPlayModeTransitions.AttachRunIdentity(id, _activeRunGuid);
                    _lastResults.lastProgressAt = NowMs();

                    // Return immediately. The registered callback owns the real lifecycle and
                    // transitions test.results to completed/failed only after RunFinished.
                    _lastResults.status = "running";
                    _lastResults.phase = "running";
                    PersistSnapshot();
                    EditorApplication.update -= TestProgressWatchdog;
                    EditorApplication.update += TestProgressWatchdog;
                    tcs.SetResult(_lastResults);
                }
                catch (ScenePolicyAuthorizationException ex)
                {
                    // Final scene preflight precedes admission; preserve any previous run and cleanup state.
                    tcs.TrySetException(ex);
                }
                catch (Exception ex)
                {
                    if (ex is TestNativeAdmissionPreflightException)
                    {
                        // No admission/API/callback exists. Preserve the previous run unchanged.
                        tcs.SetException(ex);
                        return;
                    }
                    if (ex is TestRunAdmissionException)
                    {
                        // No API/callback/runner exists; the previous result is unchanged.
                        tcs.SetException(ex);
                        return;
                    }
                    if (ex is TestRunPreflightException)
                    {
                        _pendingTerminalStatus = null;
                        tcs.SetException(ex);
                        return;
                    }
                    if (ex is TestSelectionStaleException)
                    {
                        _pendingTerminalStatus = null;
                        tcs.SetException(ex);
                        return;
                    }
                    _pendingTerminalStatus = "failed";
                    if (_lastResults != null)
                    {
                        _lastResults.status = "cleanup";
                        _lastResults.phase = "cleanup";
                        _lastResults.cleanupPending = true;
                        _lastResults.cleanupStartedAt = NowMs();
                        _lastResults.lastProgressAt = NowMs();
                    }
                    if (BeginCleanupAttempt(explicitRequest: false))
                        ScheduleCleanup();
                    tcs.SetException(ex);
                }
            });

            try
            {
                await tcs.Task;
                await _bridge.SendResultAsync(id, "test.run", SnapshotStatus(), token);
            }
            catch (Exception ex)
            {
                var root = ex is TargetInvocationException invocation && invocation.InnerException != null
                    ? invocation.InnerException
                    : ex;
                if (root is ScenePolicyAuthorizationException scenePolicyError)
                {
                    await SendScenePolicyAuthorizationErrorAsync(id, scenePolicyError, selection, token);
                    return;
                }
                if (root is ScenePreparationException preparationError)
                {
                    await _bridge.SendErrorAsync(id, "TEST_RUN_FAILED", preparationError.Message, token, "test.run",
                        UPilotSceneService.CreatePreparationErrorDetail(preparationError), exception: preparationError);
                    return;
                }
                if (root is TestNativeAdmissionPreflightException nativeAdmissionError)
                {
                    await _bridge.SendErrorAsync(id, "TEST_NATIVE_ADMISSION_FAILED", nativeAdmissionError.Message,
                        token, "test.run", errorDetail: null, exception: nativeAdmissionError);
                    return;
                }
                if (root is TestRunAdmissionException admissionError)
                {
                    await _bridge.SendErrorAsync(id, "TEST_RUN_ADMISSION_FAILED", admissionError.Message, token, "test.run",
                        new ErrorDetailPayload
                        {
                            stage = "persistence_admission", runnerStartAttempted = false,
                            nextAction = "Inspect the active TestRuns owner and persistence diagnostics before requesting a new run.",
                        }, exception: admissionError);
                    return;
                }
                if (root is TestRunPreflightException preflight)
                {
                    await SendDirtyScenePreflightErrorAsync(id, preflight, token);
                    return;
                }
                if (root is TestSelectionStaleException stale)
                {
                    await SendSelectionStaleErrorAsync(id, stale.Selection, token, stale.Message);
                    return;
                }
                await _bridge.SendErrorAsync(id, "TEST_RUN_FAILED", root.Message, token, "test.run", errorDetail: null, exception: root);
            }
        }

        internal sealed class TestRunAdmissionException : IOException
        {
            internal TestRunAdmissionException(Exception cause)
                : base("TestRuns durable admission failed; TestRunnerApi.Execute was not called. " + cause.Message, cause) { }
        }

        internal void AdmitRun(TestRunResultPayload candidate)
        {
            UPilotEditorExtensions.RequireNoBlockingWork("test.run");
            if (_isRunning || HasPendingFlowAdmission) throw new InvalidOperationException("A test run is already in progress.");
            candidate.runAdmissionId = "admission-" + Guid.NewGuid().ToString("N");
            candidate.runGuid = candidate.runAdmissionId;
            candidate.phase = "admitted";
            try
            {
                if (candidate.serviceLifecycleId != UPilotServiceLifetime.Id)
                    throw new IOException("The TestRuns admission does not belong to the current service lifetime.");
                UPilotTestRunStore.Admit(RunPersistenceDirectory, candidate);
            }
            catch (Exception ex) { throw new TestRunAdmissionException(ex); }
            // Publish in-memory ownership only after the durable reservation succeeds.
            ResetRunTracking();
            _recoveryStorageError = null;
            _lastResults = candidate;
            _isRunning = true;
        }

        private async Task SendSelectionStaleErrorAsync(
            string id, TestListResultPayload selection, CancellationToken token,
            string message = "The supplied selection snapshot no longer matches discovery; TestRunnerApi.Execute was not called.")
        {
            await _bridge.SendErrorAsync(id, "TEST_SELECTION_STALE", message, token, "test.run",
                new ErrorDetailPayload
                {
                    stage = "selection",
                    runnerStartAttempted = false,
                    nextAction = "Call unity_test_list again and use its current selectionDomain and selectionSnapshotId before retrying.",
                    selection = selection,
                });
        }

        private async Task<UPilotAutomationAuthorizationConfig> EnsureCleanScenesBeforeRunnerAsync(string id, string dirtyScenePolicy)
        {
            // Capture the shared permission once for this request without blocking the Editor thread.
            var authorization = UPilotUserPreferences.Current.AgentAuthorization;
            var tcs = new TaskCompletionSource<ScenePreparationResultPayload>(TaskCreationOptions.RunContinuationsAsynchronously);
            _bridge.EnqueueTracked(id, () =>
            {
                try { tcs.TrySetResult(UPilotSceneService.PrepareForAutomation(dirtyScenePolicy, authorization)); }
                catch (Exception ex) { tcs.TrySetException(ex); }
            });
            var prepared = await tcs.Task;
            EnsureCleanScenesBeforeRunner(prepared.remainingDirtyScenes, dirtyScenePolicy);
            return authorization;
        }

        private async Task SendDirtyScenePreflightErrorAsync(
            string id, TestRunPreflightException error, CancellationToken token)
        {
            await _bridge.SendErrorAsync(
                id,
                "UNSAVED_SCENES",
                error.Message,
                token,
                "test.run",
                CreateDirtyScenePreflightErrorDetail(error));
        }

        private async Task SendScenePolicyAuthorizationErrorAsync(
            string id, ScenePolicyAuthorizationException error, TestListResultPayload selection, CancellationToken token)
        {
            await _bridge.SendErrorAsync(id, "AUTOMATION_AUTHORIZATION_REQUIRED", error.Message, token, "test.run",
                CreateScenePolicyAuthorizationErrorDetail(error, selection), exception: error);
        }

        internal static ErrorDetailPayload CreateScenePolicyAuthorizationErrorDetail(
            ScenePolicyAuthorizationException error, TestListResultPayload selection) => new ErrorDetailPayload
        {
            stage = "preflight",
            blockedReason = "ScenePolicyAuthorizationRequired",
            nextAction = "在 设置 > 用户设置 > Agent 授权 开启“执行已选未保存场景策略”（scenePolicyExecution），" +
                "或在 高级设置 > 设置 > 用户设置 > 未保存场景统一策略 选择 block，或手动处理未保存场景后重试。",
            sideEffectsMayHaveOccurred = false,
            runnerStartAttempted = false,
            dirtyScenePolicy = error.Policy,
            dirtySceneAction = "authorization_required",
            selection = selection,
        };

        internal static ErrorDetailPayload CreateDirtyScenePreflightErrorDetail(TestRunPreflightException error) =>
            new ErrorDetailPayload
            {
                stage = "preflight",
                blockedReason = "UnsavedScenes",
                nextAction = "在 高级设置 > 设置 > 用户设置 > 未保存场景统一策略 选择 autoSave 或 ignore，" +
                    "并在 设置 > 用户设置 > Agent 授权 开启“执行已选未保存场景策略”；也可手动处理列出的未保存场景。",
                sideEffectsMayHaveOccurred = false,
                runnerStartAttempted = false,
                dirtyScenePolicy = error.DirtyScenePolicy,
                dirtySceneAction = "blocked",
                dirtySceneCount = error.DirtyScenes.Length,
                dirtyScenes = error.DirtyScenes,
            };

        private static SceneInfoPayload[] CaptureOpenSceneState()
        {
            var scenes = new SceneInfoPayload[UnityEngine.SceneManagement.SceneManager.sceneCount];
            for (int index = 0; index < scenes.Length; index++)
                scenes[index] = UPilotSceneService.BuildSceneInfo(
                    UnityEngine.SceneManagement.SceneManager.GetSceneAt(index));
            return scenes;
        }

        internal static void EnsureCleanScenesBeforeRunner(
            IEnumerable<SceneInfoPayload> scenes, string dirtyScenePolicy)
        {
            var dirtyScenes = (scenes ?? Array.Empty<SceneInfoPayload>())
                .Where(scene => scene != null && scene.isDirty)
                .Select(scene => new TestDirtyScenePayload
                {
                    scenePath = scene.scenePath ?? string.Empty,
                    sceneName = scene.sceneName ?? string.Empty,
                    isActive = scene.isActive,
                    isDirty = true,
                })
                .ToArray();
            if (dirtyScenes.Length > 0)
                throw new TestRunPreflightException(dirtyScenePolicy, dirtyScenes);
        }

        // ── test.results ────────────────────────────────────────────────────────

        private async Task HandleStatusAsync(string id, string json, CancellationToken token)
        {
            // Status is intentionally a small, polling-safe summary.  The leaf
            // table and durable event stream are available from test.results
            // (including its cursor protocol); returning either here encourages
            // clients to repeatedly consume the complete history.
            await _bridge.SendResultAsync(id, "test.status", CreateStatusSummary(SnapshotStatus()), token);
        }

        [Serializable] private sealed class StopReply
        { public string status, runGuid; public bool changed; }
        private StopReply ExistingStopReply(string requested)
        {
            var known = _activeRunGuid ?? _lastResults?.runGuid;
            if (!_isRunning || _lastResults == null || _lastResults.terminal ||
                (!string.IsNullOrWhiteSpace(requested) && requested != known))
                return new StopReply { status = "not_found", runGuid = requested ?? "", changed = false };
            if (_lastResults.cancelRequested || _lastResults.cleanupAttemptDeadlineAt > 0)
                return new StopReply { status = "ending", runGuid = known, changed = false };
            return null;
        }

        private async Task HandleCancelAsync(string id, string json, CancellationToken token)
        {
            var payload = JsonUtility.FromJson<TestCancelMessage>(json)?.payload ?? new TestCancelPayload();
            var existing = ExistingStopReply(payload.runGuid);
            if (existing != null)
            {
                await _bridge.SendResultAsync(id, "test.cancel", existing, token);
                return;
            }

            RequestCancel(force: false);
            await _bridge.SendResultAsync(id, "test.cancel", SnapshotStatus(), token);
        }

        private async Task HandleForceCleanupAsync(string id, string json, CancellationToken token)
        {
            var payload = JsonUtility.FromJson<TestCancelMessage>(json)?.payload ?? new TestCancelPayload();
            await HandleForceCleanupCoreAsync(id, payload, "test.force_cleanup", token);
        }

        private async Task HandleForceCleanupCoreAsync(
            string id,
            TestCancelPayload payload,
            string responseName,
            CancellationToken token)
        {
            var existing = ExistingStopReply(payload.runGuid);
            if (existing != null)
            {
                await _bridge.SendResultAsync(id, responseName, existing, token);
                return;
            }
            // A completed Runner needs resource cleanup, not a cancellation binding.
            RequestCancel(force: true);
            await _bridge.SendResultAsync(id, responseName, SnapshotStatus(), token);
        }

        private async Task HandleResultsAsync(string id, string json, CancellationToken token)
        {
            var payload = JsonUtility.FromJson<TestResultsMessage>(json)?.payload ?? new TestResultsPayload();
            var result = string.IsNullOrWhiteSpace(payload.runGuid)
                ? SnapshotStatus()
                : (string.Equals(payload.runGuid, _activeRunGuid ?? _lastResults?.runGuid, StringComparison.Ordinal)
                    ? SnapshotStatus() : LoadPersistedSnapshot(payload.runGuid)) ?? new TestRunResultPayload
                {
                    status = "none",
                    phase = "not_found",
                    runGuid = payload.runGuid,
                    isRunning = false,
                };
            if (payload.incremental)
            {
                if (string.IsNullOrWhiteSpace(payload.runGuid))
                {
                    await _bridge.SendErrorAsync(id, "TEST_RESULT_CURSOR_INVALID",
                        "Incremental test results require the established runGuid.", token, "test.results");
                    return;
                }
                if (string.Equals(result.phase, "not_found", StringComparison.Ordinal))
                {
                    await _bridge.SendResultAsync(id, "test.results", result, token);
                    return;
                }
                if (payload.expectedResultStreamVersion != 0
                    && payload.expectedResultStreamVersion != result.resultStreamVersion)
                {
                    await _bridge.SendErrorAsync(id, "TEST_RESULT_CURSOR_STREAM_MISMATCH",
                        "The result cursor belongs to a different result stream version.", token, "test.results");
                    return;
                }
                long earliest = GetEarliestEventSequence(result);
                if (payload.afterEventSequence < earliest - 1)
                {
                    await _bridge.SendErrorAsync(id, "TEST_RESULT_CURSOR_GAP",
                        "The requested cursor predates the retained test-result event window.", token, "test.results");
                    return;
                }
                result = CreateIncrementalResult(result, payload.afterEventSequence, payload.eventCount);
            }
            var transfer = CreateCompressedResult(result, payload.acceptCompressed && !payload.incremental);
            if (transfer != null)
                await _bridge.SendResultAsync(id, "test.results", transfer, token);
            else
                await _bridge.SendResultAsync(id, "test.results", result, token);
        }

        // ── test.list ───────────────────────────────────────────────────────────

        private async Task HandleListAsync(string id, string json, CancellationToken token)
        {
            var msg = JsonUtility.FromJson<TestListMessage>(json);
            var p   = msg?.payload ?? new TestListPayload();
            try
            {
                RequireCurrentSelectorPayload<TestListPayload>(json);
                var result = await DiscoverTestsAsync(id, NormalizeTestMode(p.testMode), p.testNames, p.fixtures, p.assemblies, p.categories, p.matchMode, p.requireAllSelectorsMatch);
                await _bridge.SendResultAsync(id, "test.list", result, token);
            }
            catch (Exception ex)
            {
                await _bridge.SendErrorAsync(id, "TEST_LIST_FAILED", ex.Message, token, "test.list", errorDetail: null, exception: ex);
            }
        }

        private Task<TestListResultPayload> DiscoverTestsAsync(
            string id, string mode, string[] testNames, string[] fixtures,
            string[] assemblies = null, string[] categories = null, string matchMode = "union", bool requireAllSelectorsMatch = true,
            Action checkOriginalOwner = null, Action<UnityEngine.Object> apiOwned = null,
            Action<UnityEngine.Object> apiReleased = null, bool directOriginalSlot = false)
        {
            ValidateSelectors(testNames, fixtures, assemblies, categories, matchMode);
            var tcs = new TaskCompletionSource<TestListResultPayload>();
            Action begin = () =>
            {
                UnityEngine.Object api = null;
                bool settled = false;
                void Complete(object root, Exception failure)
                {
                    if (settled) return;
                    settled = true;
                    TestListResultPayload selected = null;
                    try
                    {
                        checkOriginalOwner?.Invoke();
                        if (failure == null)
                            selected = ResolveTestSelection(root, mode, testNames, fixtures,
                                assemblies, categories, matchMode, requireAllSelectorsMatch);
                    }
                    catch (Exception error) { failure = failure == null ? error : new AggregateException(failure, error); }
                    try
                    {
                        if (!ReferenceEquals(api, null))
                        {
                            // A hard failure/revoked original ticket cannot implicitly destroy
                            // this UTF API. Flow retains that exact owned handle as unverified.
                            checkOriginalOwner?.Invoke();
                            if (api != null) UnityEngine.Object.DestroyImmediate(api);
                            apiReleased?.Invoke(api);
                            api = null;
                        }
                    }
                    catch (Exception error) { failure = failure == null ? error : new AggregateException(failure, error); }
                    // Completion is after the original resource release attempt, never before it.
                    if (failure != null) { ReportTestFailure("discovery", failure); tcs.TrySetException(failure); }
                    else tcs.TrySetResult(selected);
                }
                try
                {
                    checkOriginalOwner?.Invoke();
                    var apiType = FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
                    var adaptorType = FindType("UnityEditor.TestTools.TestRunner.Api.ITestAdaptor");
                    var testModeType = FindType("UnityEditor.TestTools.TestRunner.Api.TestMode");
                    if (apiType == null || adaptorType == null || testModeType == null)
                        throw new InvalidOperationException("Unity Test Runner discovery API is unavailable.");
                    var retrieve = apiType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                        .FirstOrDefault(method => method.Name == "RetrieveTestList" && method.GetParameters().Length == 2
                            && method.GetParameters()[0].ParameterType == testModeType);
                    if (retrieve == null) throw new MissingMethodException("TestRunnerApi.RetrieveTestList(TestMode, callback)");
                    checkOriginalOwner?.Invoke();
                    api = CreateOwnedApi(apiType);
                    apiOwned?.Invoke(api);
                    Action<object> onRetrieved = root => Complete(root, null);
                    Type callbackType = typeof(Action<>).MakeGenericType(adaptorType);
                    Type wrapperType = typeof(TestListCallback<>).MakeGenericType(adaptorType);
                    object wrapper = Activator.CreateInstance(wrapperType, onRetrieved);
                    Delegate callback = Delegate.CreateDelegate(callbackType, wrapper, wrapperType.GetMethod(nameof(TestListCallback<object>.Invoke)));
                    object modeValue = Enum.Parse(testModeType, mode);
                    checkOriginalOwner?.Invoke();
                    retrieve.Invoke(api, new[] { modeValue, callback });
                }
                catch (Exception error)
                {
                    if (!settled) Complete(null, error);
                    else ReportTestFailure("discovery-return-after-completion", error);
                }
            };
            if (directOriginalSlot) begin();
            else _bridge.EnqueueTracked(id, begin);
            return tcs.Task;
        }

        // ── Helpers ─────────────────────────────────────────────────────────────

        private static ScriptableObject CreateOwnedApi(Type apiType)
        {
            var api = ScriptableObject.CreateInstance(apiType);
            api.hideFlags = HideFlags.HideAndDontSave;
            return api;
        }

        private static string NormalizeTestMode(string mode)
        {
            if (string.IsNullOrEmpty(mode)) return "EditMode";
            if (mode.Equals("PlayMode", StringComparison.OrdinalIgnoreCase)) return "PlayMode";
            return "EditMode";
        }

        private TestRunResultPayload SnapshotStatus()
        {
            if (_lastResults == null)
                return new TestRunResultPayload
                {
                    status = string.IsNullOrEmpty(_recoveryStorageError) ? "none" : "unconfirmed",
                    phase = string.IsNullOrEmpty(_recoveryStorageError) ? "" : "persistence_admission",
                    testMode = "", isRunning = false, persistenceError = _recoveryStorageError ?? "",
                    nextAction = string.IsNullOrEmpty(_recoveryStorageError) ? ""
                        : "Inspect the active TestRuns owner; its identity is not verified and no runner was restored.",
                };

            _lastResults.isRunning = _isRunning;
            _lastResults.runGuid = _activeRunGuid ?? _lastResults.runGuid;
            if (_lastResults.disposition == null) RefreshUnresolvedResources();
            return _lastResults;
        }

        internal static TestResultTransferPayload CreateCompressedResult(TestRunResultPayload source,
            bool acceptCompressed)
        {
            if (!acceptCompressed || source == null) return null;
            // Only this read-only projection opts in. Do not modify snapshots,
            // silently drop fields, or change the Bridge's 4 MiB frame budget.
            var json = JsonUtility.ToJson(source);
            int size = Encoding.UTF8.GetByteCount(json);
            if (size < 2 * 1024 * 1024 || size > 64 * 1024 * 1024) return null;
            byte[] bytes = Encoding.UTF8.GetBytes(json);
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, System.IO.Compression.CompressionLevel.Fastest, true))
                    gzip.Write(bytes, 0, bytes.Length);
                string encoded = Convert.ToBase64String(output.ToArray());
                if (encoded.Length >= size) return null;
                return new TestResultTransferPayload
                {
                    uncompressedBytes = size,
                    compressedResult = encoded,
                };
            }
        }

        internal static TestRunResultPayload CreateIncrementalResult(TestRunResultPayload source,
            long afterEventSequence, int eventCount)
        {
            var copy = JsonUtility.FromJson<TestRunResultPayload>(JsonUtility.ToJson(source ?? new TestRunResultPayload()));
            copy.results = new List<TestResultItemPayload>();
            copy.events ??= new List<TestRunEventPayload>();
            copy.earliestEventSequence = GetEarliestEventSequence(copy);
            int boundedCount = Math.Max(1, Math.Min(eventCount, 1000));
            copy.events = copy.events.Where(item => item.sequence > afterEventSequence)
                .OrderBy(item => item.sequence).Take(boundedCount).ToList();
            copy.lastDeliveredEventSequence = copy.events.Count == 0
                ? Math.Max(0, afterEventSequence)
                : copy.events[copy.events.Count - 1].sequence;
            copy.cursorAccepted = true;
            return copy;
        }

        internal static TestRunResultPayload CreateStatusSummary(TestRunResultPayload source)
        {
            var copy = JsonUtility.FromJson<TestRunResultPayload>(
                JsonUtility.ToJson(source ?? new TestRunResultPayload()));
            // These collections can contain every completed leaf and up to ten
            // thousand stream events.  Counts, first/last failure diagnostics,
            // stream version, and sequence boundaries remain available above.
            copy.results = new List<TestResultItemPayload>();
            copy.events = new List<TestRunEventPayload>();
            copy.cursorAccepted = false;
            copy.lastDeliveredEventSequence = 0;
            return copy;
        }

        internal static long GetEarliestEventSequence(TestRunResultPayload source)
        {
            if (source?.events == null || source.events.Count == 0)
                return Math.Max(1, (source?.nextEventSequence ?? 0) + 1);
            return source.events.Min(item => item.sequence);
        }

        private void RequestCancel(bool force)
        {
            RequireOrdinaryNativeOwnership();
            if (!_isRunning || _lastResults == null)
                return;

            if (string.IsNullOrWhiteSpace(_activeRunGuid))
                throw new InvalidOperationException("Cleanup requires the original runGuid; no Runner API was invoked.");

            if (!BeginCleanupAttempt(explicitRequest: true))
                return;
            if (_lastResults.disposition != null)
            {
                // An explicit same-run cleanup retries only the original disposition commit.
                ContinueDispositionCommit();
                if (!_lastResults.terminal) ScheduleCleanup();
                return;
            }
            string runnerState = ProbeFrameworkRun(out _);
            if (runnerState == "inactive")
            {
                ResolveCleanupErrors(_lastResults, "cancel-binding");
                FinalizeCancelledRun();
                return;
            }
            if (runnerState == "unknown")
            {
                _lastResults.status = "cleanup";
                _lastResults.phase = "cleanup";
                _lastResults.cleanupPending = true;
                PersistSnapshot();
                ScheduleCleanup();
                return;
            }

            if (_lastResults.cancelRequested)
            {
                // An uncertain response permits observation only, not another cancellation path.
                if (force && _lastResults.cancelAccepted)
                    ScheduleForceStop();
                else
                    ScheduleCancelCompletionMonitor();
                return;
            }

            Type apiType = !ReferenceEquals(_activeApi, null) ? _activeApi.GetType() : FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
            try
            {
                if (_cancelApiType != apiType || _cancelMethod == null)
                {
                    _cancelApiType = apiType;
                    _cancelMethod = ResolveRunnerAdapter(apiType).Cancel;
                }
            }
            catch (Exception ex)
            {
                Exception root = RootException(ex);
                string diagnostic = "Runner binding unavailable before cancellation; no cancel API was invoked. "
                    + root.GetType().Name + ": " + root.Message;
                _lastResults.cancelBinding = diagnostic;
                _lastResults.recoveryDiagnostic = diagnostic;
                _lastResults.nextAction = "This task is aborted; no cancel API was invoked. Observe the original run; do not replay start or cancellation. Underlying Unity execution may still be running.";
                _lastResults.lastProgressAt = NowMs();
                AddCleanupError("cancel-binding", root);
                RequireCleanupRecovery(_lastResults.nextAction);
                throw new InvalidOperationException(diagnostic, root);
            }
            ResolveCleanupErrors(_lastResults, "cancel-binding");
            _lastResults.cancelBinding = _cancelMethod.DeclaringType.Assembly.FullName + "::" + _cancelMethod;
            _lastResults.cancelRequested = true;
            _lastResults.cancelAttemptCount++;
            _lastResults.stopRequestedAt = _lastResults.stopRequestedAt > 0
                ? _lastResults.stopRequestedAt
                : NowMs();
            _lastResults.status = force ? "stopping" : "cancel_requested";
            _lastResults.phase = _lastResults.status;
            _lastResults.lastProgressAt = NowMs();

            if (string.IsNullOrWhiteSpace(_activeRunGuid))
                return;

            PersistSnapshot();
            if (!string.IsNullOrWhiteSpace(_lastResults.persistenceError))
                throw new IOException("Cancellation intent could not be persisted; Runner was not called.");
            try
            {
                _lastResults.cancelAccepted = InvokeOfficialCancelOnce(_cancelMethod, _activeRunGuid, () => { });
            }
            catch (Exception ex)
            {
                _lastResults.recoveryDiagnostic = "Cancel response is unknown: " + ex.Message;
                PersistSnapshot();
                ScheduleCancelCompletionMonitor();
                throw;
            }
            if (_lastResults.cancelAccepted)
            {
                _lastResults.status = "stopping";
                _lastResults.phase = "stopping";
                _lastResults.stoppingAt = _lastResults.stoppingAt > 0
                    ? _lastResults.stoppingAt
                    : NowMs();
                ScheduleCancelCompletionMonitor();
            }
            PersistSnapshot();
            ScheduleCancelCompletionMonitor();
            if (force && _lastResults.cancelAccepted)
                ScheduleForceStop();
        }

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        internal static MethodInfo ResolveCancelMethod(Type apiType)
        {
            var method = apiType?.GetMethod("CancelTestRun", BindingFlags.Public | BindingFlags.Static,
                null, new[] { typeof(string) }, null);
            if (method != null && method.ReturnType == typeof(bool)) return method;
            string candidates = apiType == null ? "(type unavailable)" : string.Join("; ",
                apiType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                    .Where(item => item.Name.Contains("Cancel")).Select(item => item.ToString()));
            throw new InvalidOperationException("TEST_CANCEL_BINDING_UNAVAILABLE: assembly="
                + apiType?.Assembly.FullName + "; type=" + apiType?.FullName + "; candidates=" + candidates);
        }

        private sealed class CompleteMethodSelection
        {
            internal string assembly;
            internal string fullName;
            internal List<TestLeafIdentityPayload> leaves;
        }

        private static string SelectionNodeKey(string assembly, string fullName) =>
            NormalizeAssemblyName(assembly).ToUpperInvariant() + "\n" + fullName;

        private static void CollectDiscoveredLeafTests(
            object node, List<TestLeafIdentityPayload> tests, HashSet<string> assemblies,
            List<CompleteMethodSelection> methods, Dictionary<string, int> nodeNameCounts,
            string fixtureName = "", string assemblyName = "", string[] inheritedCategories = null)
        {
            if (node == null)
                return;

            Type nodeType = node.GetType();
            string typeName = Convert.ToString(GetProperty(GetProperty(node, "TypeInfo"), "FullName"));
            if (!string.IsNullOrWhiteSpace(typeName))
                fixtureName = typeName;
            bool isTestAssembly = (bool)(nodeType.GetProperty("IsTestAssembly")?.GetValue(node) ?? false);
            if (isTestAssembly)
            {
                assemblyName = Convert.ToString(nodeType.GetProperty("Name")?.GetValue(node));
                if (string.IsNullOrWhiteSpace(assemblyName))
                    assemblyName = Convert.ToString(nodeType.GetProperty("FullName")?.GetValue(node));
                if (!string.IsNullOrWhiteSpace(assemblyName))
                    assemblies.Add(assemblyName);
            }
            var categories = new HashSet<string>(inheritedCategories ?? Array.Empty<string>(), StringComparer.Ordinal);
            if (GetProperty(node, "Categories") is IEnumerable categoryValues)
                foreach (object value in categoryValues)
                    if (value is string category && !string.IsNullOrEmpty(category)) categories.Add(category);

            bool isSuite = (bool)(nodeType.GetProperty("IsSuite")?.GetValue(node) ?? false);
            var children = nodeType.GetProperty("Children")?.GetValue(node) as IEnumerable;
            bool hasChildren = false;
            int firstLeaf = tests.Count;
            int childCount = 0;
            bool runnableLeavesOnly = true;
            string nodeName = Convert.ToString(GetProperty(node, "FullName"));
            if (children != null)
            {
                foreach (object child in children)
                {
                    hasChildren = true;
                    childCount++;
                    runnableLeavesOnly &= GetProperty(child, "IsSuite") is bool childIsSuite && !childIsSuite
                        && GetProperty(child, "HasChildren") is bool childHasChildren && !childHasChildren
                        && string.Equals(Convert.ToString(GetProperty(child, "RunState")), "Runnable", StringComparison.Ordinal);
                    CollectDiscoveredLeafTests(child, tests, assemblies, methods, nodeNameCounts,
                        fixtureName, assemblyName, categories.ToArray());
                }
            }

            // A complete method is not a complete fixture: selecting a fixture can skip an
            // Explicit method. Explicit/unknown child leaves also need exact leaf selectors.
            string runState = Convert.ToString(GetProperty(node, "RunState"));
            if (isSuite && !isTestAssembly && childCount > 1 && runnableLeavesOnly
                && tests.Count - firstLeaf == childCount
                && GetProperty(node, "TestCaseCount") is int caseCount && caseCount == childCount
                && GetProperty(node, "Method") != null && !string.IsNullOrEmpty(nodeName)
                && !string.IsNullOrEmpty(assemblyName) && (runState == "Runnable" || runState == "Explicit"))
            {
                methods.Add(new CompleteMethodSelection { assembly = NormalizeAssemblyName(assemblyName),
                    fullName = nodeName, leaves = tests.GetRange(firstLeaf, childCount) });
            }

            if (!isSuite && !hasChildren)
            {
                string fullName = nodeType.GetProperty("FullName")?.GetValue(node) as string;
                if (string.IsNullOrWhiteSpace(assemblyName))
                {
                    assemblyName = Convert.ToString(GetProperty(node, "AssemblyName"));
                    object typeInfo = GetProperty(node, "TypeInfo");
                    object assembly = GetProperty(typeInfo, "Assembly");
                    if (string.IsNullOrWhiteSpace(assemblyName))
                        assemblyName = Convert.ToString(GetProperty(assembly, "Name"));
                }
                if (!string.IsNullOrWhiteSpace(assemblyName))
                    assemblies.Add(assemblyName);
                if (!string.IsNullOrEmpty(fullName))
                    tests.Add(new TestLeafIdentityPayload
                    {
                        assembly = assemblyName ?? "", fixture = fixtureName, fullName = fullName,
                        uniqueName = Convert.ToString(GetProperty(node, "UniqueName")),
                        id = Convert.ToString(GetProperty(node, "Id")),
                        categories = categories.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
                    });
            }
            if (!string.IsNullOrEmpty(nodeName))
            {
                string key = SelectionNodeKey(assemblyName, nodeName);
                nodeNameCounts.TryGetValue(key, out int count);
                nodeNameCounts[key] = count + 1;
            }
        }

        private static void RequireCurrentSelectorPayload<T>(string json)
        {
            var definitions = Flow.FlowEditorModules.Current.Definitions;
            var payload = definitions.SchemaProperty(definitions.ParseObject(json), "payload");
            definitions.RequireType(payload, "object");
            var allowed = new HashSet<string>(typeof(T).GetFields().Select(field => field.Name), StringComparer.Ordinal);
            foreach (var field in payload.Elements())
                if (!allowed.Contains(definitions.SchemaName(field)))
                    throw new ArgumentException("Unknown test selector field: " + definitions.SchemaName(field));
        }

        public static void ValidateSelectors(string[] testNames, string[] fixtures,
            string[] assemblies = null, string[] categories = null, string matchMode = "union")
        {
            if (matchMode == null || (!string.Equals(matchMode, "union", StringComparison.OrdinalIgnoreCase) && !string.Equals(matchMode, "intersection", StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("matchMode must be union or intersection.");
            var groups = new[] { testNames, fixtures, assemblies, categories };
            if (groups.All(group => group == null)) return;
            var selectors = groups.Where(group => group != null).SelectMany(group => group).ToArray();
            if (groups.Any(group => group != null && group.Length == 0) ||
                selectors.Length == 0 || selectors.Length > 256 || selectors.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException("Provide 1 to 256 non-empty exact selectors; empty arrays never mean all tests.");
        }

        internal static void ValidateExpectedSelectionIdentity(string expectedSelectionDomain,
            string expectedSelectionSnapshotId)
        {
            bool hasDomain = !string.IsNullOrWhiteSpace(expectedSelectionDomain);
            bool hasSnapshot = !string.IsNullOrWhiteSpace(expectedSelectionSnapshotId);
            if (hasDomain != hasSnapshot)
                throw new ArgumentException("expectedSelectionDomain and expectedSelectionSnapshotId must be supplied together.");
        }

        internal static bool SelectionSnapshotMatches(TestListResultPayload selection,
            string expectedSelectionDomain, string expectedSelectionSnapshotId)
        {
            ValidateExpectedSelectionIdentity(expectedSelectionDomain, expectedSelectionSnapshotId);
            // The expected identity is an optimistic-concurrency assertion, not a
            // substitute for validating the discovered selection itself. Callers
            // may omit it, but they must never be able to start a run from
            // a selection belonging to an old callback domain or with a forged
            // snapshot id.
            if (selection == null
                || !string.Equals(selection.selectionDomain, CallbackDomain, StringComparison.Ordinal)
                || string.IsNullOrWhiteSpace(selection.selectionSnapshotId)
                || !string.Equals(selection.selectionSnapshotId, CreateSelectionSnapshotId(selection), StringComparison.Ordinal))
                return false;
            if (!HasExpectedSelectionIdentity(expectedSelectionDomain, expectedSelectionSnapshotId))
                return true;
            return string.Equals(expectedSelectionDomain, selection.selectionDomain, StringComparison.Ordinal)
                && string.Equals(expectedSelectionSnapshotId, selection.selectionSnapshotId, StringComparison.Ordinal);
        }

        internal static bool RunSelectionMatches(TestListResultPayload selection,
            string expectedSelectionDomain, string expectedSelectionSnapshotId)
        {
            ValidateExpectedSelectionIdentity(expectedSelectionDomain, expectedSelectionSnapshotId);
            if (selection == null)
                return !HasExpectedSelectionIdentity(expectedSelectionDomain, expectedSelectionSnapshotId);
            return SelectionSnapshotMatches(selection, expectedSelectionDomain, expectedSelectionSnapshotId);
        }

        private static bool HasExpectedSelectionIdentity(string expectedSelectionDomain,
            string expectedSelectionSnapshotId) =>
            !string.IsNullOrWhiteSpace(expectedSelectionDomain)
            && !string.IsNullOrWhiteSpace(expectedSelectionSnapshotId);

        private static TestListResultPayload CreateUnavailableSelection(string mode) =>
            new TestListResultPayload
            {
                testMode = mode,
                selectionDomain = CallbackDomain,
                selectionSnapshotId = string.Empty,
                runnerStartAttempted = false,
            };

        internal static string CreateSelectionSnapshotId(TestListResultPayload selection)
        {
            if (selection == null)
                return string.Empty;
            var canonical = new StringBuilder();
            void Append(string value)
            {
                string normalized = value ?? string.Empty;
                canonical.Append(normalized.Length).Append(':').Append(normalized).Append('|');
            }
            Append(selection.testMode);
            Append(selection.matchMode);
            Append(selection.requireAllSelectorsMatch ? "true" : "false");
            Append(selection.discoveryStatus);
            Append(selection.discoveredCount.ToString());
            Append(selection.matchedCount.ToString());
            foreach (var test in (selection.selectedTests ?? new List<TestLeafIdentityPayload>())
                         .OrderBy(item => item.assembly, StringComparer.Ordinal)
                         .ThenBy(item => item.fixture, StringComparer.Ordinal)
                         .ThenBy(item => item.fullName, StringComparer.Ordinal)
                         .ThenBy(item => item.uniqueName, StringComparer.Ordinal))
            {
                Append(test.assembly);
                Append(test.fixture);
                Append(test.fullName);
                Append(test.uniqueName);
                Append(test.id);
                foreach (var category in (test.categories ?? Array.Empty<string>()).OrderBy(item => item, StringComparer.Ordinal))
                    Append(category);
            }
            foreach (var selector in (selection.selectors ?? new List<TestSelectorMatchPayload>()))
            {
                Append(selector.kind);
                Append(selector.selector);
                Append(selector.matchedCount.ToString());
                foreach (var candidate in (selector.candidates ?? new List<string>()).OrderBy(item => item, StringComparer.Ordinal))
                    Append(candidate);
            }
            foreach (var selector in (selection.unmatchedSelectors ?? new List<TestSelectorMatchPayload>()))
            {
                Append(selector.kind);
                Append(selector.selector);
                Append(selector.matchedCount.ToString());
                foreach (var candidate in (selector.candidates ?? new List<string>()).OrderBy(item => item, StringComparer.Ordinal))
                    Append(candidate);
            }
            foreach (var selector in (selection.duplicateSelectors ?? new List<TestSelectorMatchPayload>()))
            {
                Append(selector.kind);
                Append(selector.selector);
                Append(selector.matchedCount.ToString());
                foreach (var candidate in (selector.candidates ?? new List<string>()).OrderBy(item => item, StringComparer.Ordinal))
                    Append(candidate);
            }
            using var sha256 = SHA256.Create();
            return BitConverter.ToString(sha256.ComputeHash(Encoding.UTF8.GetBytes(canonical.ToString())))
                .Replace("-", string.Empty).ToLowerInvariant();
        }

        public static TestListResultPayload ResolveTestSelection(
            object root, string mode, string[] testNames = null, string[] fixtures = null,
            string[] assemblies = null, string[] categories = null, string matchMode = "union", bool requireAllSelectorsMatch = true)
        {
            ValidateSelectors(testNames, fixtures, assemblies, categories, matchMode);
            matchMode = matchMode.ToLowerInvariant();
            var allTests = new List<TestLeafIdentityPayload>();
            var discoveredAssemblies = new HashSet<string>(StringComparer.Ordinal);
            var methods = new List<CompleteMethodSelection>();
            var nodeNameCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            CollectDiscoveredLeafTests(root, allTests, discoveredAssemblies, methods, nodeNameCounts);
            var result = new TestListResultPayload
            {
                testMode = mode, matchMode = matchMode,
                requireAllSelectorsMatch = requireAllSelectorsMatch, selectionDomain = CallbackDomain,
                discoveredCount = allTests.Count,
                assemblies = discoveredAssemblies.OrderBy(name => name, StringComparer.Ordinal).ToList(),
                assemblyCount = discoveredAssemblies.Count,
            };
            var groups = new[] { testNames, fixtures, assemblies, categories };
            var selected = new HashSet<TestLeafIdentityPayload>();
            if (groups.All(group => group == null))
            {
                selected.UnionWith(allTests);
            }
            else
            {
                bool first = true;
                string[] kinds = { "testName", "fixture", "assembly", "category" };
                for (int index = 0; index < groups.Length; index++)
                {
                    if (groups[index] == null) continue;
                    var groupMatches = new HashSet<TestLeafIdentityPayload>();
                    var seenSelectors = new HashSet<string>(StringComparer.Ordinal);
                    foreach (string rawSelector in groups[index])
                    {
                        string selector = NormalizeSelector(kinds[index], rawSelector);
                        if (!seenSelectors.Add(selector))
                        {
                            result.duplicateSelectors.Add(new TestSelectorMatchPayload { kind = kinds[index], selector = selector });
                            continue;
                        }
                        var matches = allTests.Where(item => index == 0 ? item.fullName == selector :
                            index == 1 ? item.fixture == selector :
                            index == 2 ? NormalizeAssemblyName(item.assembly) == NormalizeAssemblyName(selector) :
                            item.categories.Contains(selector)).ToList();
                        var selectorMatch = new TestSelectorMatchPayload
                        {
                            kind = kinds[index],
                            selector = selector,
                            matchedCount = matches.Count,
                            candidates = matches.Count == 0
                                ? SelectorCandidates(allTests, index, selector)
                                : new List<string>(),
                        };
                        result.selectors.Add(selectorMatch);
                        if (matches.Count == 0)
                            result.unmatchedSelectors.Add(selectorMatch);
                        groupMatches.UnionWith(matches);
                    }
                    if (first || matchMode == "union") selected.UnionWith(groupMatches);
                    else selected.IntersectWith(groupMatches);
                    first = false;
                }
            }
            if (selected.GroupBy(item => NormalizeAssemblyName(item.assembly) + "\n" + item.fullName, StringComparer.Ordinal).Any(group => group.Count() > 1))
                throw new ArgumentException("Duplicate full names within one assembly cannot be isolated by this Runner.");
            result.selectedTests = selected.OrderBy(item => item.assembly, StringComparer.Ordinal).ThenBy(item => item.fullName, StringComparer.Ordinal).ToList();
            result.tests = result.selectedTests.Select(item => item.fullName).ToList();
            result.matchedCount = result.selectedTests.Count;
            result.selectionValid = result.unmatchedSelectors.Count == 0;
            result.discoveryStatus = result.discoveredCount == 0 ? "no_tests" : (result.matchedCount == 0 ? "filter_no_match" : "tests_discovered");
            result.selectionSnapshotId = CreateSelectionSnapshotId(result);
            var completeMethods = methods.Where(method => method.leaves.All(selected.Contains)
                && nodeNameCounts[SelectionNodeKey(method.assembly, method.fullName)] == 1).ToArray();
            if (completeMethods.Length > 0)
            {
                var covered = new HashSet<TestLeafIdentityPayload>(completeMethods.SelectMany(method => method.leaves));
                result.runnerTestNames = result.selectedTests.GroupBy(test => NormalizeAssemblyName(test.assembly), StringComparer.Ordinal)
                    .ToDictionary(group => group.Key, group => group.Where(test => !covered.Contains(test)).Select(test => test.fullName)
                        .Concat(completeMethods.Where(method => method.assembly == group.Key).Select(method => method.fullName))
                        .OrderBy(name => name, StringComparer.Ordinal).ToArray(), StringComparer.Ordinal);
                result.runnerSelectionSnapshotId = result.selectionSnapshotId;
            }
            return result;
        }

        private static string NormalizeSelector(string kind, string value)
        {
            string normalized = value?.Trim() ?? string.Empty;
            return kind == "assembly" ? NormalizeAssemblyName(normalized) : normalized;
        }

        private static List<string> SelectorCandidates(
            IEnumerable<TestLeafIdentityPayload> tests, int selectorKindIndex, string selector)
        {
            var testList = tests?.ToList() ?? new List<TestLeafIdentityPayload>();
            if (selectorKindIndex == 0)
            {
                // A full name is unambiguous within a single assembly.  When
                // the same name is discovered from more than one assembly, include
                // the normalized assembly so a diagnostic never hides the second
                // exact, assembly-isolated leaf.
                var duplicatedAcrossAssemblies = new HashSet<string>(
                    testList.Where(item => !string.IsNullOrWhiteSpace(item.fullName))
                        .GroupBy(item => item.fullName, StringComparer.Ordinal)
                        .Where(group => group.Select(item => NormalizeAssemblyName(item.assembly))
                            .Distinct(StringComparer.Ordinal).Skip(1).Any())
                        .Select(group => group.Key),
                    StringComparer.Ordinal);
                return testList
                    .Where(item => !string.IsNullOrWhiteSpace(item.fullName))
                    // Diagnostics only: a base method is not silently expanded into leaves.
                    .OrderBy(item => item.fullName.StartsWith((selector ?? string.Empty) + "(", StringComparison.Ordinal) ? 0 : 1)
                    .ThenBy(item => item.fullName, StringComparer.Ordinal)
                    .ThenBy(item => NormalizeAssemblyName(item.assembly), StringComparer.Ordinal)
                    .Select(item => duplicatedAcrossAssemblies.Contains(item.fullName)
                        ? NormalizeAssemblyName(item.assembly) + "::" + item.fullName
                        : item.fullName)
                    .Distinct(StringComparer.Ordinal)
                    .Take(10)
                    .ToList();
            }
            IEnumerable<string> values = selectorKindIndex switch
            {
                1 => testList.Select(item => item.fixture),
                2 => testList.Select(item => NormalizeAssemblyName(item.assembly)),
                3 => testList.SelectMany(item => item.categories ?? Array.Empty<string>()),
                _ => Array.Empty<string>(),
            };
            return values
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(value => value, StringComparer.Ordinal)
                .Take(10)
                .ToList();
        }

        private static string NormalizeAssemblyName(string name) =>
            name != null && name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? name.Substring(0, name.Length - 4) : name ?? "";

        internal static Array CreateSelectionFilters(TestListResultPayload selection, Type filterType, Type testModeType)
        {
            if (selection.selectedTests.Count == 0)
                throw new InvalidOperationException("Empty selection must not reach TestRunnerApi.Execute.");
            var namesField = filterType.GetField("testNames");
            var assembliesField = filterType.GetField("assemblyNames");
            var modeField = filterType.GetField("testMode");
            if (namesField == null || assembliesField == null || modeField == null || testModeType == null)
                throw new InvalidOperationException("Runner cannot represent exact assembly-isolated selectors.");
            bool useCompleteMethods = selection.runnerTestNames != null
                && selection.runnerSelectionSnapshotId == selection.selectionSnapshotId
                && SelectionSnapshotMatches(selection, "", "");
            var groups = selection.selectedTests.GroupBy(item => NormalizeAssemblyName(item.assembly), StringComparer.Ordinal).ToArray();
            var filters = Array.CreateInstance(filterType, groups.Length);
            for (int index = 0; index < groups.Length; index++)
            {
                if (string.IsNullOrEmpty(groups[index].Key))
                    throw new InvalidOperationException("Selected test has no verified assembly identity.");
                var filter = Activator.CreateInstance(filterType);
                modeField.SetValue(filter, Enum.Parse(testModeType, selection.testMode));
                namesField.SetValue(filter, useCompleteMethods && selection.runnerTestNames.TryGetValue(groups[index].Key, out var names)
                    ? names : groups[index].Select(item => item.fullName).ToArray());
                assembliesField.SetValue(filter, new[] { groups[index].Key });
                filters.SetValue(filter, index);
            }
            return filters;
        }

        private sealed class TestListCallback<T>
        {
            private readonly Action<object> _callback;

            public TestListCallback(Action<object> callback)
            {
                _callback = callback;
            }

            public void Invoke(T root)
            {
                _callback(root);
            }
        }

        private static Type FindType(string fullName)
        {
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                var type = assembly.GetType(fullName);
                if (type != null) return type;
            }
            return null;
        }

        private object CreateCallbackProxy(Type callbacksType)
        {
            var create = typeof(DispatchProxy)
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .First(method => method.Name == "Create" && method.IsGenericMethodDefinition);
            var proxy = create.MakeGenericMethod(callbacksType, typeof(TestCallbackProxy)).Invoke(null, null);
            ((TestCallbackProxy)proxy).Initialize(this, _activeRunGuid, CallbackDomain);
            return proxy;
        }

        private static void RegisterCallbacks(Type apiType, object api, Type callbacksType, object callback)
        {
            var register = apiType.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(method => method.Name == "RegisterCallbacks" && method.IsGenericMethodDefinition);
            if (register == null)
                throw new Exception("TestRunnerApi.RegisterCallbacks method not found.");

            register = register.MakeGenericMethod(callbacksType);
            var args = register.GetParameters()
                .Select((parameter, index) => index == 0
                    ? callback
                    : (parameter.HasDefaultValue ? parameter.DefaultValue : Activator.CreateInstance(parameter.ParameterType)))
                .ToArray();
            register.Invoke(api, args);
        }

        private static TestConsolePhasePayload NewConsolePhase(string phase)
        {
            var result = new TestConsolePhasePayload { phase = phase, startedAt = NowMs(), domain = CallbackDomain };
            try
            {
                if (UPilotConsoleCaptureService.TryGetActiveSequenceBoundary(out var session, out var next))
                { result.source = "persistentCapture"; result.captureSessionId = session; result.startSequence = next; }
                else
                { result.source = "consoleDelta"; result.startSequence = UPilotConsoleService.MarkSequence(); }
            }
            catch (Exception ex) { result.source = "unavailable"; result.gapReason = ex.GetType().Name; }
            return result;
        }

        internal static void EndConsolePhase(TestConsolePhasePayload phase)
        {
            if (phase == null || phase.endedAt != 0) return;
            var end = NewConsolePhase(phase.phase);
            phase.endedAt = end.startedAt;
            phase.endSequence = end.startSequence - 1;
            bool same = phase.domain == end.domain && phase.source == end.source
                && phase.captureSessionId == end.captureSessionId && phase.startSequence <= end.startSequence;
            phase.coverage = same && phase.source == "persistentCapture" ? "complete" : "partial";
            phase.gapReason = !same ? "capture_switch_reload_or_cursor_reset" : phase.source != "persistentCapture"
                ? "console_cursor_clear_or_reload_not_detectable" : "";
            if (same && phase.source == "consoleDelta")
            {
                try { phase.logs = UPilotConsoleService.ReadPhaseRange((int)phase.startSequence, (int)phase.endSequence); }
                catch (Exception ex) { phase.gapReason = "console_read_failed:" + ex.GetType().Name; }
                if (phase.endSequence - phase.startSequence >= 500) phase.gapReason += ";record_limit_500";
            }
            if (phase.phase == "sceneRestore" && same)
            { phase.coverage = "partial"; phase.gapReason = "public_scene_events_only_not_full_restore_boundary"; }
        }

        private void OnSceneOpening(string path, UnityEditor.SceneManagement.OpenSceneMode mode)
        {
            if (_lastResults == null || !_lastResults.cleanupPending) return;
            if (_lastResults.consolePhases.Count(p => p.phase == "sceneRestore") >= 32) return;
            _lastResults.consolePhases.Add(NewConsolePhase("sceneRestore"));
            PersistSnapshot();
        }

        private void OnSceneOpened(UnityEngine.SceneManagement.Scene scene, UnityEditor.SceneManagement.OpenSceneMode mode)
        {
            var phase = _lastResults?.consolePhases.LastOrDefault(p => p.phase == "sceneRestore" && p.endedAt == 0);
            EndConsolePhase(phase);
            if (phase != null) PersistSnapshot();
        }

        private void OnRunStarted()
        {
            if (!_isRunning || _cleanupScheduled || _lastResults?.resultAuthoritative == true) return;
            if (_lastResults != null)
            {
                if (!_lastResults.consolePhases.Any(p => p.phase == "testExecution"))
                {
                    _lastResults.consolePhases.Add(NewConsolePhase("testExecution"));
                    UnityEditor.SceneManagement.EditorSceneManager.sceneOpening += OnSceneOpening;
                    UnityEditor.SceneManagement.EditorSceneManager.sceneOpened += OnSceneOpened;
                }
                MarkFirstProgressObserved();
                _lastResults.status = "running";
                _lastResults.phase = "running";
                _lastResults.lastProgressAt = NowMs();
                PersistSnapshot();
            }
        }

        private void OnTestStarted(object test)
        {
            if (!_isRunning || _cleanupScheduled || _lastResults == null || _lastResults.resultAuthoritative)
                return;

            if (Convert.ToBoolean(GetProperty(test, "IsSuite") ?? false))
                return;

            MarkFirstProgressObserved();
            _lastResults.currentTest = Convert.ToString(GetProperty(test, "FullName"))
                ?? Convert.ToString(GetProperty(test, "Name"))
                ?? string.Empty;
            _lastResults.phase = "test";
            _lastResults.lastProgressAt = NowMs();
            AppendEvent(_lastResults, "test_started", _lastResults.currentTest, "");
            PersistSnapshot();
        }

        private void OnTestFinished(object testResult)
        {
            if (!_isRunning || _cleanupScheduled || _lastResults?.resultAuthoritative == true) return;
            var test = GetProperty(testResult, "Test");
            if (test == null)
            {
                _lastResults.lastProgressAt = NowMs();
                PersistSnapshot();
                return;
            }
            if (Convert.ToBoolean(GetProperty(test, "IsSuite") ?? false)) return;
            string name = Convert.ToString(GetProperty(test, "FullName"))
                ?? Convert.ToString(GetProperty(test, "Name")) ?? string.Empty;
            string leafKey = Convert.ToString(GetProperty(test, "UniqueName"));
            // A name is display text, not a stable parameterized-leaf identity.
            // Keep a diagnostic/progress timestamp for an unmappable callback,
            // but never let it inflate live passed/failed/skipped counts.
            if (string.IsNullOrWhiteSpace(leafKey))
            {
                _lastResults.lastProgressAt = NowMs();
                _lastResults.recoveryDiagnostic = "Ignored TestFinished callback without a stable UniqueName; live leaf counters were not changed.";
                PersistSnapshot();
                return;
            }
            string status = Convert.ToString(GetProperty(testResult, "TestStatus")) ?? "Inconclusive";
            if (RecordLeafCompletion(_lastResults, leafKey, name, status))
            {
                _lastResults.lastProgressAt = NowMs();
                PersistSnapshot();
            }
        }

        private void OnRunFinished(object rootResult)
        {
            if (!_isRunning || _lastResults == null || _lastResults.resultAuthoritative) return;
            EndConsolePhase(_lastResults.consolePhases.LastOrDefault(p => p.phase == "testExecution"));
            if (!_lastResults.consolePhases.Any(p => p.phase == "cleanup"))
                _lastResults.consolePhases.Add(NewConsolePhase("cleanup"));
            bool recoveryBlocked = _lastResults.phase == "recovery_required";
            // UTF's PlayMode RunFinished callback precedes its ExitPlayModeTask.
            // Do not invent a new exit intent if an exit is already in progress.
            if (ShouldRecordFrameworkExit(_lastResults,
                    EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode))
                UPilotPlayModeTransitions.RegisterIntent("testFramework", "edit",
                    _lastResults.originatingRequestId, _lastResults.originatingCommandId,
                    _lastResults.operationId, "testFramework.RunFinished", _lastResults.runGuid);
            try
            {
                var results = new List<TestResultItemPayload>();
                CollectLeafResults(rootResult, results);
                foreach (var item in results)
                    RecordFinalLeafResult(_lastResults, item);
                _pendingTerminalStatus = ApplyRunResults(_lastResults, results, _lastResults.cancelRequested);
                _lastResults.completedLeafCount = _lastResults.total;
                _lastResults.passedSoFar = _lastResults.passed;
                _lastResults.failedSoFar = _lastResults.failed;
                _lastResults.skippedSoFar = _lastResults.skipped;
                _lastResults.lastCompletedTest = results.LastOrDefault()?.testName ?? string.Empty;
                _lastResults.firstFailure = results.FirstOrDefault(item => item.testStatus == "Failed")?.testName ?? string.Empty;
                _lastResults.intermediate = false;
                _lastResults.outcomeStatus = _pendingTerminalStatus;
                _lastResults.resultAuthoritative = true;
                if (_lastResults.outcomeStatus == "failed")
                    ReportTestFailure("run-result", reason: $"failed={_lastResults.failed} firstFailure={_lastResults.firstFailure}", terminal: true);
            }
            catch (Exception ex)
            {
                _pendingTerminalStatus = null;
                _lastResults.outcomeStatus = "unknown";
                _lastResults.resultAuthoritative = false;
                ReportTestFailure("result-decode", ex);
                _lastResults.recoveryDiagnostic = "RunFinished result decode failed: " + ex;
            }
            finally
            {
                _lastResults.status = "cleanup";
                _lastResults.phase = recoveryBlocked ? "recovery_required" : "cleanup";
                _lastResults.cleanupStatus = recoveryBlocked ? "recovery_required" : "running";
                _lastResults.cleanupPending = true;
                _lastResults.cleanupStartedAt = _lastResults.cleanupStartedAt > 0
                    ? _lastResults.cleanupStartedAt
                    : NowMs();
                _lastResults.currentTest = null;
                _lastResults.lastProgressAt = NowMs();
                PersistSnapshot();
                // UTF invokes RunFinished before post-build cleanup / unlocking reloads and
                // before unregistering its Runner. Release only OUR callback/API while the
                // original domain still owns them; the Runner/Editor/final-commit barrier
                // remains in CleanupActiveRun. A late result never renews recovery authority.
                if (!recoveryBlocked && !IsFlowManagedRun)
                {
                    if (_lastResults.resultAuthoritative && BeginCleanupAttempt(explicitRequest: false))
                        ReleaseAndPersistRunnerResources();
                    ScheduleCleanup();
                }
            }
        }

        internal static bool ShouldRecordFrameworkExit(TestRunResultPayload result, bool stablePlayMode)
        {
            return stablePlayMode && result != null && !string.IsNullOrEmpty(result.runGuid)
                && string.Equals(result.testMode, "PlayMode", StringComparison.OrdinalIgnoreCase);
        }

        internal void ObservePlayModeTransition(PlayModeTransitionRecord transition)
        {
            if (_lastResults == null || transition == null || string.IsNullOrEmpty(transition.runGuid)
                || transition.runGuid != _lastResults.runGuid || transition.at < _lastResults.startedAt) return;
            _lastResults.playModeTransition = transition;
            PersistSnapshot(clearActivePointer: !_isRunning);
        }

        internal static string ApplyRunResults(TestRunResultPayload target, List<TestResultItemPayload> results, bool canceled)
        {
            target.results = results ?? new List<TestResultItemPayload>();
            target.total = target.results.Count;
            target.passed = target.results.Count(item => item.testStatus == "Passed");
            target.failed = target.results.Count(item => item.testStatus == "Failed");
            target.skipped = target.results.Count(item => item.testStatus == "Skipped" || item.testStatus == "Inconclusive");
            target.noTests = target.total == 0;
            target.discoveryStatus = target.noTests ? "no_tests" : "tests_discovered";
            if (canceled) return "aborted";
            if (target.noTests) return "no_tests";
            return target.failed > 0 ? "failed" : "completed";
        }

        internal static bool RecordLeafCompletion(TestRunResultPayload target, string leafKey, string testName, string testStatus)
        {
            if (target == null) return false;
            leafKey = string.IsNullOrWhiteSpace(leafKey) ? testName ?? string.Empty : leafKey;
            target.events ??= new List<TestRunEventPayload>();
            // Results retain completed identities after the bounded event window
            // evicts their callbacks. Keep the event check for older event-only snapshots.
            if (target.results?.Any(item => item != null
                    && string.Equals(item.leafKey, leafKey, StringComparison.Ordinal)) == true
                || target.events.Any(item => item != null
                    && (item.kind == "leaf_completed" || item.kind == "leaf_corrected")
                    && string.Equals(item.leafKey, leafKey, StringComparison.Ordinal)))
                return false;
            AppendEvent(target, "leaf_completed", testName, testStatus, leafKey);
            UpsertLeafResult(target, new TestResultItemPayload
            {
                leafKey = leafKey,
                testName = testName ?? string.Empty,
                testStatus = testStatus ?? string.Empty,
                duration = 0f,
                message = string.Empty,
                stackTrace = string.Empty,
            });
            target.completedLeafCount++;
            target.lastCompletedTest = testName ?? string.Empty;
            target.intermediate = true;
            switch (testStatus)
            {
                case "Passed": target.passedSoFar++; break;
                case "Failed":
                    target.failedSoFar++;
                    if (string.IsNullOrWhiteSpace(target.firstFailure)) target.firstFailure = testName ?? string.Empty;
                    break;
                case "Skipped":
                case "Inconclusive": target.skippedSoFar++; break;
            }
            return true;
        }

        internal static void RecordFinalLeafResult(TestRunResultPayload target, TestResultItemPayload item)
        {
            if (target == null || item == null) return;
            item.leafKey = string.IsNullOrWhiteSpace(item.leafKey) ? item.testName ?? string.Empty : item.leafKey;
            // Read the complete leaf table before replacing its metadata. Event
            // eviction (including an evicted correction) must not invent completion.
            var previousResult = target.results?.FirstOrDefault(existing => existing != null
                && string.Equals(existing.leafKey, item.leafKey, StringComparison.Ordinal));
            var previousEvent = previousResult == null
                ? target.events?.LastOrDefault(eventItem => eventItem != null
                    && (eventItem.kind == "leaf_completed" || eventItem.kind == "leaf_corrected")
                    && string.Equals(eventItem.leafKey, item.leafKey, StringComparison.Ordinal))
                : null;
            string previousStatus = previousResult?.testStatus ?? previousEvent?.testStatus;
            bool previouslyCompleted = previousResult != null || previousEvent != null;
            UpsertLeafResult(target, item);
            if (!previouslyCompleted)
                AppendEvent(target, "leaf_completed", item.testName, item.testStatus, item.leafKey);
            else if (!string.Equals(previousStatus, item.testStatus, StringComparison.Ordinal))
                AppendEvent(target, "leaf_corrected", item.testName, item.testStatus, item.leafKey);
        }

        private static void UpsertLeafResult(TestRunResultPayload target, TestResultItemPayload item)
        {
            if (target == null || item == null) return;
            target.results ??= new List<TestResultItemPayload>();
            string leafKey = string.IsNullOrWhiteSpace(item.leafKey) ? item.testName ?? string.Empty : item.leafKey;
            item.leafKey = leafKey;
            int index = target.results.FindIndex(existing => existing != null
                && string.Equals(existing.leafKey, leafKey, StringComparison.Ordinal));
            if (index >= 0) target.results[index] = item;
            else target.results.Add(item);
        }

        private static void AppendEvent(TestRunResultPayload target, string kind, string testName, string testStatus,
            string leafKey = "")
        {
            if (target == null) return;
            target.events ??= new List<TestRunEventPayload>();
            target.nextEventSequence++;
            target.events.Add(new TestRunEventPayload
            {
                sequence = target.nextEventSequence,
                kind = kind ?? string.Empty,
                leafKey = leafKey ?? string.Empty,
                testName = testName ?? string.Empty,
                testStatus = testStatus ?? string.Empty,
                observedAt = NowMs(),
            });
            const int maxRetainedEvents = 10000;
            if (target.events.Count > maxRetainedEvents)
            {
                target.events.RemoveRange(0, target.events.Count - maxRetainedEvents);
                target.eventsTruncated = true;
            }
            target.earliestEventSequence = GetEarliestEventSequence(target);
        }

        private static void CollectLeafResults(object result, List<TestResultItemPayload> output)
        {
            if (result == null) return;
            var children = GetProperty(result, "Children") as IEnumerable;
            var childList = children?.Cast<object>().Where(child => child != null).ToList()
                ?? new List<object>();
            if (childList.Count > 0)
            {
                foreach (var child in childList)
                    CollectLeafResults(child, output);
                return;
            }

            var test = GetProperty(result, "Test");
            if (Convert.ToBoolean(GetProperty(test, "IsSuite") ?? false))
                return;
            var status = Convert.ToString(GetProperty(result, "TestStatus")) ?? "Inconclusive";
            output.Add(new TestResultItemPayload
            {
                leafKey = Convert.ToString(GetProperty(test, "UniqueName"))
                    ?? Convert.ToString(GetProperty(test, "FullName"))
                    ?? Convert.ToString(GetProperty(test, "Name"))
                    ?? "(unknown)",
                testName = Convert.ToString(GetProperty(test, "FullName"))
                    ?? Convert.ToString(GetProperty(test, "Name"))
                    ?? "(unknown)",
                testStatus = status,
                duration = Convert.ToSingle(GetProperty(result, "Duration") ?? 0f),
                message = Convert.ToString(GetProperty(result, "Message")) ?? string.Empty,
                stackTrace = Convert.ToString(GetProperty(result, "StackTrace")) ?? string.Empty,
            });
        }

        private static object GetProperty(object target, string propertyName)
        {
            return target?.GetType()
                .GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance)
                ?.GetValue(target);
        }

        private bool BeginCleanupAttempt(bool explicitRequest)
        {
            if (IsFlowManagedRun) return false;
            if (_lastResults == null || _lastResults.terminal) return false;
            long now = NowMs();
            if (_lastResults.cleanupAttemptDeadlineAt > 0 && now >= _lastResults.cleanupAttemptDeadlineAt)
            {
                RequireCleanupRecovery("The single cleanup deadline expired.");
                return false;
            }
            if (_lastResults.cleanupAttemptDeadlineAt == 0)
            {
                _lastResults.cleanupAttemptDeadlineAt = now + CleanupAttemptBudgetMs;
                _lastResults.phase = "cleanup";
                _lastResults.cleanupStatus = "running";
                _lastResults.cleanupPending = true;
                _lastResults.cleanupSucceeded = false;
                _nextCleanupProbeAt = 0;
                _cleanupProbeDelayMs = InitialCleanupProbeDelayMs;
                PersistSnapshot(); // Intent/deadline must be durable before any release or cancel.
            }
            if (!string.IsNullOrWhiteSpace(_lastResults.persistenceError))
            {
                ScheduleCleanup();
                return false;
            }
            return true;
        }

        private void StopCleanupScheduling()
        {
            UnityEditor.SceneManagement.EditorSceneManager.sceneOpening -= OnSceneOpening;
            UnityEditor.SceneManagement.EditorSceneManager.sceneOpened -= OnSceneOpened;
            EditorApplication.update -= ForceStopTick;
            EditorApplication.update -= CleanupActiveRunFromUpdate;
            EditorApplication.update -= ReattachPersistedRun;
            EditorApplication.update -= RecoveredRunWatchdog;
            EditorApplication.update -= TestProgressWatchdog;
            EditorApplication.delayCall -= CleanupActiveRun;
            _cleanupScheduled = false;
            s_recoveryCallbackAttached = false;
        }

        private void ResetRunTracking()
        {
            StopCleanupScheduling();
            _cleanupOwnershipUnknown = false;
            _editorCleanupPending = false;
            _forceStopRequested = false;
            _activeRunGuid = null;
            _officialExecuteAdmissionId = null;
            _officialCancelRunGuid = null;
            _pendingTerminalStatus = null;
            _activeApi = null;
            _activeCallback = null;
            ResetFlowNativeEvidence();
        }

        internal void ResetActive()
        {
            if (InvalidateFlowNativeOwnerForServiceReset()) return;
            StopCleanupScheduling();
            _isRunning = false;
            _activeRunGuid = null; // Invalidate callback proxy before releasing registrations.
            _pendingTerminalStatus = null;
            if (_lastResults != null && !_lastResults.terminal && IsNonTerminal(_lastResults.status))
            {
                _lastResults.status = "aborted"; _lastResults.phase = "aborted";
                _lastResults.terminal = true; _lastResults.isRunning = false;
                _lastResults.cleanupPending = false; _lastResults.cleanupSucceeded = false;
                _lastResults.terminalReason = "UPilot service hard stop; underlying Unity execution may still be running.";
                try { PersistSnapshot(true); } catch { /* History cannot keep the active slot alive. */ }
            }
            try { ReleaseOwnedRunnerResources(hardReset: true); }
            finally { _activeCallback = null; _activeApi = null; _lastResults = null; }
        }

        private void RequireCleanupRecovery(string reason)
        {
            StopCleanupScheduling();
            if (_lastResults.disposition == null) RefreshUnresolvedResources();
            _isRunning = false;
            _activeRunGuid = null;
            _pendingTerminalStatus = null;
            _lastResults.isRunning = false;
            _lastResults.status = "aborted";
            _lastResults.phase = "aborted";
            _lastResults.terminal = true;
            _lastResults.cleanupStatus = "failed";
            _lastResults.cleanupPending = false;
            _lastResults.cleanupSucceeded = false;
            _lastResults.nextAction = reason;
            _lastResults.terminalReason = reason;
            _lastResults.endedAt = _lastResults.endedAt > 0 ? _lastResults.endedAt : NowMs();
            PersistSnapshot(clearActivePointer: true);
        }

        private void CleanupActiveRun()
        {
            if (IsFlowManagedRun) return;
            if (_lastResults == null || _lastResults.terminal) return;
            if (_lastResults.disposition != null) { ContinueDispositionCommit(); return; }
            long now = NowMs();
            if (now < _nextCleanupProbeAt) return;
            if (_lastResults.cleanupAttemptDeadlineAt <= 0 || now >= _lastResults.cleanupAttemptDeadlineAt)
            {
                RequireCleanupRecovery("The single cleanup deadline expired; this task is aborted. Project hard stop is available.");
                return;
            }
            // A failed result/intent write must be repaired before releasing its callback/API.
            if (!string.IsNullOrWhiteSpace(_lastResults.persistenceError))
            {
                PersistSnapshot();
                if (!string.IsNullOrWhiteSpace(_lastResults.persistenceError))
                {
                    ScheduleNextCleanupProbe(now, stateChanged: false);
                    return;
                }
            }
            if (_cleanupOwnershipUnknown && !_lastResults.cleanupResourcesReleased)
            {
                RequireCleanupRecovery("Original callback/API release has no durable evidence after Reload; no replacement API was created.");
                return;
            }
            if (!string.IsNullOrWhiteSpace(_activeRunGuid))
            {
                string previousRunnerState = _lastResults.runnerState;
                string previousDiagnostic = _lastResults.recoveryDiagnostic;
                bool previousEditorCleanupPending = _editorCleanupPending;
                bool previousCleanupPending = _lastResults.cleanupPending;
                bool previousCleanupSucceeded = _lastResults.cleanupSucceeded;
                var runnerState = ProbeFrameworkRun(out _);
                bool editorClean = !EditorApplication.isCompiling && !EditorApplication.isUpdating
                    && (!string.Equals(_lastResults.testMode, "PlayMode", StringComparison.OrdinalIgnoreCase)
                        || (!EditorApplication.isPlaying && !EditorApplication.isPlayingOrWillChangePlaymode));
                _editorCleanupPending = !editorClean;
                if (runnerState != "inactive" || !editorClean)
                {
                    _lastResults.cleanupPending = true;
                    _lastResults.cleanupSucceeded = false;
                    bool resourcesChanged = !UnresolvedResourcesMatchCurrentState();
                    if (resourcesChanged) RefreshUnresolvedResources();
                    bool stateChanged = previousRunnerState != _lastResults.runnerState
                        || previousDiagnostic != _lastResults.recoveryDiagnostic
                        || previousEditorCleanupPending != _editorCleanupPending
                        || previousCleanupPending != _lastResults.cleanupPending
                        || previousCleanupSucceeded != _lastResults.cleanupSucceeded || resourcesChanged;
                    if (stateChanged) PersistSnapshot();
                    ScheduleNextCleanupProbe(now, stateChanged);
                    return;
                }
            }
            if (NowMs() >= _lastResults.cleanupAttemptDeadlineAt)
            {
                RequireCleanupRecovery("Cleanup budget expired while observing Runner/Editor; no new release was attempted.");
                return;
            }
            if (!ReleaseAndPersistRunnerResources())
            {
                if (_lastResults.phase != "recovery_required") ScheduleNextCleanupProbe(now, false);
                return;
            }
            if (!_lastResults.resultAuthoritative || string.IsNullOrWhiteSpace(_lastResults.outcomeStatus)
                || _lastResults.outcomeStatus == "unknown" || _lastResults.outcomeStatus == "pending")
            {
                RequireCleanupRecovery("Resources released, but the original business outcome remains unknown; do not replay start.");
                return;
            }
            if (_lastResults.cleanupErrors.Any(error => !error.StartsWith("persistence-commit:", StringComparison.Ordinal)))
            {
                RequireCleanupRecovery("Unresolved cleanup stages remain; successful resource release did not clear unrelated errors.");
                return;
            }
            if (NowMs() >= _lastResults.cleanupAttemptDeadlineAt)
            {
                RequireCleanupRecovery("Cleanup budget expired; this task is aborted. Resource release evidence is retained; do not retry cleanup or replay start.");
                return;
            }
            var candidate = _lastResults.ShallowCopyForPersistence();
            // Resolve commit errors only in the independent candidate, published after commit.
            ResolveCleanupErrors(candidate, "persistence-commit");
            candidate.persistenceError = "";
            candidate.status = candidate.outcomeStatus;
            candidate.phase = candidate.status;
            candidate.isRunning = false;
            candidate.currentTest = null;
            candidate.endedAt = candidate.endedAt > 0 ? candidate.endedAt : NowMs();
            candidate.lastProgressAt = NowMs();
            candidate.cleanupPending = false;
            candidate.cleanupSucceeded = true;
            candidate.terminal = true;
            candidate.cleanupStatus = "completed";
            foreach (var phase in candidate.consolePhases) EndConsolePhase(phase);
            candidate.unresolvedResources.Clear();
            candidate.nextAction = "";
            candidate.recoveryDiagnostic = "";
            try
            {
                SaveSnapshot(candidate, active: false, clearActive: true);
                // Publish only after the snapshot, last pointer and original active pointer committed.
                _lastResults = candidate;
                _isRunning = false;
                _activeRunGuid = null;
                _pendingTerminalStatus = null;
                _forceStopRequested = false;
                StopCleanupScheduling();
                Logger.CloseDiagnostics(candidate.runGuid);
            }
            catch (Exception ex)
            {
                // Snapshot may already be durable. Preserve sequence and terminal-time monotonicity.
                _lastResults.snapshotSequence = Math.Max(_lastResults.snapshotSequence, candidate.snapshotSequence);
                _lastResults.endedAt = Math.Max(_lastResults.endedAt, candidate.endedAt);
                _lastResults.cleanupStatus = "committing";
                _lastResults.persistenceError = ex.GetType().Name + ": " + ex.Message;
                AddCleanupError("persistence-commit", ex);
                RequireCleanupRecovery("Terminal result persistence failed: " + ex.Message);
            }
        }

        private void ScheduleCleanup()
        {
            if (IsFlowManagedRun) return;
            if (_cleanupScheduled || _lastResults == null || _lastResults.terminal || _lastResults.phase == "recovery_required") return;
            // Only live completion/explicit cleanup creates a first window. Recovery checks before scheduling.
            if (_lastResults.cleanupAttemptDeadlineAt == 0)
                BeginCleanupAttempt(explicitRequest: false);
            if (_cleanupScheduled || _lastResults.terminal) return;
            _cleanupScheduled = true;
            _cleanupProbeDelayMs = InitialCleanupProbeDelayMs;
            _nextCleanupProbeAt = 0;
            EditorApplication.delayCall += CleanupActiveRun;
            EditorApplication.update += CleanupActiveRunFromUpdate;
        }

        private void ScheduleNextCleanupProbe(long now, bool stateChanged)
        {
            _cleanupProbeDelayMs = stateChanged
                ? InitialCleanupProbeDelayMs
                : Math.Min(MaximumCleanupProbeDelayMs, Math.Max(InitialCleanupProbeDelayMs, _cleanupProbeDelayMs * 2));
            _nextCleanupProbeAt = now + _cleanupProbeDelayMs;
        }

        private bool ReleaseAndPersistRunnerResources()
        {
            if (_lastResults.cleanupResourcesReleased)
                return string.IsNullOrWhiteSpace(_lastResults.persistenceError);
            if (_cleanupOwnershipUnknown)
            {
                RequireCleanupRecovery("Original callback/API ownership is unknown; no replacement API was created.");
                return false;
            }
            if (_lastResults.cleanupAttemptDeadlineAt <= 0 || NowMs() >= _lastResults.cleanupAttemptDeadlineAt)
            {
                RequireCleanupRecovery("Cleanup budget expired before releasing owned callback/API resources.");
                return false;
            }
            if (!ReleaseOwnedRunnerResources())
            {
                RequireCleanupRecovery("Callback/API release failed; this task is aborted without retrying resource release.");
                return false;
            }
            _lastResults.cleanupResourcesReleased = true;
            // Positive evidence is distinct from Runner completion. If this write fails,
            // keep the slot occupied; Reload must not infer release from missing references.
            PersistSnapshot();
            return string.IsNullOrWhiteSpace(_lastResults.persistenceError);
        }

        internal bool ReleaseOwnedRunnerResources(bool hardReset = false, Action checkOriginalOwner = null)
        {
            if (IsFlowManagedRun && (hardReset || checkOriginalOwner == null))
                throw new InvalidOperationException("FLOW_NATIVE_EXPLICIT_RELEASE_REQUIRED");
            checkOriginalOwner?.Invoke();
            var api = _activeApi;
            var callback = _activeCallback;
            if (callback != null)
            {
                try
                {
                    var apiType = !ReferenceEquals(api, null) ? api.GetType() : FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
                    var unregister = ResolveRunnerAdapter(apiType).Unregister;
                    var callbacksType = callback.GetType().GetInterfaces()
                        .FirstOrDefault(type => type.FullName == "UnityEditor.TestTools.TestRunner.Api.ICallbacks");
                    if (unregister == null || callbacksType == null)
                        throw new MissingMethodException("UnregisterTestCallback<T>(T) is unavailable.");
                    if (!unregister.IsStatic && ReferenceEquals(api, null))
                        throw new InvalidOperationException("Instance callback registration owner is unavailable; no replacement API was created.");
                    checkOriginalOwner?.Invoke();
                    var invoker = CallbackUnregisterInvokerForTests;
                    if (invoker != null) invoker(unregister, callbacksType, callback);
                    else unregister.MakeGenericMethod(callbacksType).Invoke(unregister.IsStatic ? null : api,
                        new[] { callback });
                    _activeCallback = null;
                    ResolveCleanupErrors(_lastResults, "callback-unregister");
                }
                catch (Exception ex)
                {
                    AddCleanupError("callback-unregister", RootException(ex));
                }
            }

            if (!ReferenceEquals(api, null) && _activeCallback == null)
            {
                if (!hardReset && _lastResults?.cleanupAttemptDeadlineAt > 0 && NowMs() >= _lastResults.cleanupAttemptDeadlineAt)
                    return false;
                try
                {
                    if (api != null)
                    {
                        checkOriginalOwner?.Invoke();
                        var destroyer = ApiDestroyerForTests;
                        if (destroyer != null) destroyer(api);
                        else UnityEngine.Object.DestroyImmediate(api);
                    }
                    _activeApi = null;
                    ResolveCleanupErrors(_lastResults, "api-release");
                }
                catch (Exception ex)
                {
                    AddCleanupError("api-release", RootException(ex));
                }
            }
            RefreshUnresolvedResources();
            return _activeCallback == null && ReferenceEquals(_activeApi, null);
        }

        private void ReportTestFailure(string stage, Exception error = null, string reason = "", bool terminal = false)
        {
            string run = _lastResults?.runGuid ?? _activeRunGuid ?? "";
            string message = $"runGuid={run} stage={stage} {reason}";
            try
            {
                if (FailureDiagnosticForTests != null) FailureDiagnosticForTests(message, error);
                else Logger.ReportFailure("TEST", message, error, run, terminal, fingerprint: stage + "|" + reason);
            }
            catch (Exception diagnosticError) { Logger.ReportFailure("TEST", "Test diagnostic callback failed", diagnosticError, run); }
        }

        private void AddCleanupError(string stage, Exception error)
        {
            if (_lastResults == null) return;
            string message = stage + ": " + error.GetType().Name + ": " + error.Message;
            ReportTestFailure(stage, error);
            if (!_lastResults.cleanupErrors.Contains(message)) _lastResults.cleanupErrors.Add(message);
        }

        private static void ResolveCleanupErrors(TestRunResultPayload snapshot, string stage)
        {
            if (snapshot == null) return;
            snapshot.cleanupErrorHistory ??= new List<string>();
            for (int index = snapshot.cleanupErrors.Count - 1; index >= 0; index--)
            {
                string error = snapshot.cleanupErrors[index];
                if (!error.StartsWith(stage + ":", StringComparison.Ordinal)) continue;
                if (!snapshot.cleanupErrorHistory.Contains(error)) snapshot.cleanupErrorHistory.Add(error);
                snapshot.cleanupErrors.RemoveAt(index);
            }
        }

        private UPilotTestRunnerAdapter ResolveRunnerAdapter(Type apiType)
        {
            return (RunnerAdapterResolverForTests ?? UPilotTestRunnerAdapter.Get)(apiType);
        }

        private static Exception RootException(Exception error)
        {
            while (error is TargetInvocationException invocation && invocation.InnerException != null)
                error = invocation.InnerException;
            return error;
        }

        private void CleanupActiveRunFromUpdate()
        {
            CleanupActiveRun();
        }

        private void ScheduleForceStop()
        {
            if (IsFlowManagedRun) return;
            if (!_isRunning || _lastResults == null)
                return;
            _forceStopRequested = true;
            _forceStopDeadline = NowMs() + 5000;
            EditorApplication.update -= ForceStopTick;
            EditorApplication.update += ForceStopTick;
        }

        private void ScheduleCancelCompletionMonitor()
        {
            if (IsFlowManagedRun) return;
            if (!_isRunning || _lastResults == null)
                return;
            EditorApplication.update -= ForceStopTick;
            EditorApplication.update += ForceStopTick;
        }

        private void ForceStopTick()
        {
            if (IsFlowManagedRun) return;
            if (!_isRunning || _lastResults == null)
            {
                EditorApplication.update -= ForceStopTick;
                return;
            }
            if (_lastResults.phase == "recovery_required")
            {
                EditorApplication.update -= ForceStopTick;
                return;
            }
            long now = NowMs();
            if (_lastResults.cleanupAttemptDeadlineAt <= 0 || now >= _lastResults.cleanupAttemptDeadlineAt)
            {
                RequireCleanupRecovery("Cancellation observation budget expired; this task is aborted. Observe the original run; do not retry cleanup or replay start.");
                return;
            }
            if (now < _nextCleanupProbeAt) return;
            ScheduleNextCleanupProbe(now, false);
            try
            {
                string runnerState = ProbeFrameworkRun(out object runner);
                if (runnerState == "unknown") return;

                // CancelTestRun can unregister the runner without invoking ICallbacks.RunFinished.
                // Once the framework no longer owns the job, it is safe to finish UPilot cleanup.
                if (runnerState == "inactive")
                {
                    FinalizeCancelledRun();
                    return;
                }

                if (!_forceStopRequested || NowMs() < _forceStopDeadline || _lastResults.forceStopAttempted)
                    return;

                _lastResults.forceStopAttempted = true;
                PersistSnapshot();
                if (!string.IsNullOrWhiteSpace(_lastResults.persistenceError)) return;
                MethodInfo stopRun = runner?.GetType().GetMethod("StopRun", BindingFlags.NonPublic | BindingFlags.Instance);
                if (stopRun == null)
                    throw new Exception("Test Framework active runner cleanup entry was not found.");

                stopRun.Invoke(runner, null);
                PersistSnapshot();
            }
            catch (Exception ex)
            {
                Exception root = ex is TargetInvocationException invocation && invocation.InnerException != null
                    ? invocation.InnerException
                    : ex;
                ReportTestFailure("force-stop", root);
                _lastResults.forceStopError = root.Message;
                _lastResults.lastProgressAt = NowMs();
            }
        }

        private void FinalizeCancelledRun()
        {
            EditorApplication.update -= ForceStopTick;
            _forceStopRequested = false;
            _lastResults.status = "cleanup";
            _lastResults.phase = "cleanup";
            _lastResults.cleanupPending = true;
            _lastResults.cleanupStartedAt = _lastResults.cleanupStartedAt > 0
                ? _lastResults.cleanupStartedAt
                : NowMs();
            _lastResults.currentTest = null;
            _lastResults.lastProgressAt = NowMs();
            if (_lastResults.resultAuthoritative && !string.IsNullOrWhiteSpace(_lastResults.outcomeStatus)
                && _lastResults.outcomeStatus != "unknown" && _lastResults.outcomeStatus != "pending")
                _pendingTerminalStatus = _lastResults.outcomeStatus;
            else if (_lastResults.cancelAccepted || _lastResults.forceStopSucceeded)
            {
                _pendingTerminalStatus = "aborted";
                _lastResults.outcomeStatus = "aborted";
                _lastResults.resultAuthoritative = true;
            }
            PersistSnapshot();
            ScheduleCleanup();
        }

        private bool UnresolvedResourcesMatchCurrentState()
        {
            if (_lastResults == null || _lastResults.unresolvedResources == null)
                return false;
            int index = 0;
            if (_isRunning && _lastResults.runnerState != "inactive"
                && !NextResourceMatches(_lastResults.unresolvedResources, ref index, "test-runner-job"))
                return false;
            if (!string.IsNullOrWhiteSpace(_activeRunGuid)
                && !NextRunGuidResourceMatches(_lastResults.unresolvedResources, ref index, _activeRunGuid))
                return false;
            if (!ReferenceEquals(_activeApi, null)
                && !NextResourceMatches(_lastResults.unresolvedResources, ref index, "test-runner-api"))
                return false;
            if (_activeCallback != null
                && !NextResourceMatches(_lastResults.unresolvedResources, ref index, "test-callback"))
                return false;
            if (_editorCleanupPending
                && !NextResourceMatches(_lastResults.unresolvedResources, ref index, "editor-playmode"))
                return false;
            return index == _lastResults.unresolvedResources.Count;
        }

        private static bool NextResourceMatches(List<string> resources, ref int index, string expected)
        {
            if (index >= resources.Count || !string.Equals(resources[index], expected, StringComparison.Ordinal))
                return false;
            index++;
            return true;
        }

        private static bool NextRunGuidResourceMatches(List<string> resources, ref int index, string runGuid)
        {
            if (index >= resources.Count) return false;
            const string prefix = "run-guid:";
            string value = resources[index];
            if (value == null || value.Length != prefix.Length + runGuid.Length
                || !value.StartsWith(prefix, StringComparison.Ordinal)
                || string.Compare(value, prefix.Length, runGuid, 0, runGuid.Length, StringComparison.Ordinal) != 0)
                return false;
            index++;
            return true;
        }

        private void RefreshUnresolvedResources()
        {
            if (_lastResults == null || _lastResults.terminal)
                return;
            if (_cleanupOwnershipUnknown && !_lastResults.cleanupResourcesReleased) return;
            _lastResults.unresolvedResources.Clear();
            if (_isRunning && _lastResults.runnerState != "inactive")
                _lastResults.unresolvedResources.Add("test-runner-job");
            if (!string.IsNullOrWhiteSpace(_activeRunGuid))
                _lastResults.unresolvedResources.Add($"run-guid:{_activeRunGuid}");
            if (!ReferenceEquals(_activeApi, null))
                _lastResults.unresolvedResources.Add("test-runner-api");
            if (_activeCallback != null)
                _lastResults.unresolvedResources.Add("test-callback");
            if (_editorCleanupPending)
                _lastResults.unresolvedResources.Add("editor-playmode");
            _lastResults.cleanupPending = !_lastResults.terminal && (_lastResults.cancelRequested || _lastResults.status == "cleanup")
                && _lastResults.unresolvedResources.Count > 0;
        }

        private void RecoverPersistedState()
        {
            try { UPilotTestRunStore.RetirePreviousLifetime(RunPersistenceDirectory, UPilotServiceLifetime.Id); }
            catch (Exception ex)
            {
                ReportTestFailure("recover-state", ex);
                _recoveryStorageError = ex.GetType().Name + ": " + ex.Message;
                return; // An unreadable/unknown owner is not an empty TestRuns store.
            }
            string runGuid = ReadPointer(ActiveRunPointerPath);
            bool active = !string.IsNullOrWhiteSpace(runGuid);
            if (!active)
                runGuid = ReadPointer(LastRunPointerPath);
            if (string.IsNullOrWhiteSpace(runGuid))
                return;

            _lastResults = PersistenceDirectoryForTests == null ? LoadPersistedSnapshot(runGuid)
                : UPilotTestRunStore.Read(Path.Combine(RunPersistenceDirectory, runGuid + ".json"));
            RecoverLoadedRun(active);
        }

        private void RecoverLoadedRun(bool active)
        {
            if (_lastResults == null || _lastResults.serviceLifecycleId != UPilotServiceLifetime.Id)
            { _lastResults = null; return; }

            if (IsFlowManagedRun)
            {
                RecoverFlowNativeReadOnly(active);
                return;
            }

            if (active && !_lastResults.terminal && !string.IsNullOrEmpty(_lastResults.runAdmissionId)
                && _lastResults.runGuid == _lastResults.runAdmissionId)
            {
                // Never reattach/cancel with a provisional ID, replay Execute or renew a deadline.
                _isRunning = false;
                _activeRunGuid = null;
                _cleanupOwnershipUnknown = true;
                _lastResults.outcomeStatus = "unknown";
                RequireCleanupRecovery("TestRuns admission was interrupted before the UTF run GUID was committed; "
                    + "no runner was restored or replayed. Underlying Unity execution may still be running.");
                return;
            }
            _isRunning = active && !_lastResults.terminal;
            _activeRunGuid = _isRunning ? _lastResults.runGuid : null;
            _lastResults.isRunning = _isRunning;
            if (_isRunning)
            {
                if (_lastResults.disposition != null)
                {
                    _lastResults.terminal = false;
                    _lastResults.cleanupPending = true;
                    _lastResults.phase = "cleanup";
                    ScheduleCleanup(); // Persistence only; never repeat resource release.
                    return;
                }
                bool cleanupRecovery = _lastResults.cleanupPending || _lastResults.status == "cleanup"
                    || _lastResults.resultAuthoritative || _lastResults.cancelRequested;
                if (cleanupRecovery)
                {
                    _cleanupOwnershipUnknown = !_lastResults.cleanupResourcesReleased;
                    _lastResults.status = "cleanup";
                    _lastResults.cleanupPending = true;
                    _lastResults.cleanupSucceeded = false;
                    if (_lastResults.phase == "recovery_required" || _cleanupOwnershipUnknown
                        || _lastResults.cleanupAttemptDeadlineAt <= NowMs())
                    {
                        RequireCleanupRecovery("Original cleanup budget expired or callback/API ownership cannot be proven after Reload; "
                            + "the task is aborted without replay or replacement resources. Underlying Unity execution may still be running.");
                        return;
                    }
                    _lastResults.phase = "cleanup";
                    _pendingTerminalStatus = _lastResults.outcomeStatus;
                    ScheduleCleanup();
                    return;
                }
                _lastResults.phase = "recovering_after_reload";
                _lastResults.callbackDomain = CallbackDomain;
                if (_lastResults.resultAuthoritative && !string.IsNullOrWhiteSpace(_lastResults.outcomeStatus)
                    && _lastResults.outcomeStatus != "pending" && _lastResults.outcomeStatus != "unknown")
                    _pendingTerminalStatus = _lastResults.outcomeStatus;
                _lastResults.terminalReason = string.Empty;
                _recoveryDeadline = NowMs() + 30000;
                _recoveryInactiveObservations = 0;
                _nextRecoveryProbeAt = _recoveryDeadline;
                if (!string.IsNullOrWhiteSpace(_pendingTerminalStatus))
                {
                    _lastResults.status = "cleanup";
                    _lastResults.phase = "cleanup";
                    ScheduleCleanup();
                }
            }
        }

        private bool CanReattachPersistedRun() => _lastResults != null && !IsFlowManagedRun
            && _lastResults.status != "cleanup" && _lastResults.phase != "recovery_required"
            && !_lastResults.cancelRequested && !_lastResults.cleanupResourcesReleased
            && !_cleanupOwnershipUnknown;

        private void ReattachPersistedRun()
        {
            if (!CanReattachPersistedRun() || !_isRunning || string.IsNullOrWhiteSpace(_activeRunGuid) || _activeCallback != null
                || !string.IsNullOrWhiteSpace(_pendingTerminalStatus))
            {
                EditorApplication.update -= ReattachPersistedRun;
                return;
            }
            try
            {
                Type apiType = FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
                Type callbacksType = FindType("UnityEditor.TestTools.TestRunner.Api.ICallbacks");
                if (apiType == null || callbacksType == null)
                {
                    if (NowMs() < _recoveryDeadline)
                        return;
                    MarkRecoveredRunOrphaned();
                    return;
                }
                var api = _activeApi ?? CreateOwnedApi(apiType);
                _activeApi = api;
                var callback = CreateCallbackProxy(callbacksType);
                RegisterCallbacks(apiType, api, callbacksType, callback);
                _activeApi = api;
                _activeCallback = callback;
                _lastResults.phase = "running_recovered";
                _lastResults.lastProgressAt = NowMs();
                PersistSnapshot();
                _recoveryDeadline = NowMs() + 30000;
                _recoveryInactiveObservations = 0;
                _nextRecoveryProbeAt = NowMs();
                s_recoveryCallbackAttached = true;
                EditorApplication.update -= ReattachPersistedRun;
                EditorApplication.update += RecoveredRunWatchdog;
            }
            catch (Exception ex)
            {
                AddCleanupError("callback-reattach", ex);
                PersistSnapshot();
            }
        }

        private void MarkRecoveredRunOrphaned()
        {
            if (!_lastResults.resultAuthoritative) _lastResults.outcomeStatus = "unknown";
            RequireCleanupRecovery("Test Runner callback was not recovered within the Reload observation deadline; "
                + "the task is aborted and its assertion outcome remains unchanged. Do not replay test start.");
        }

        private void RecoveredRunWatchdog()
        {
            if (IsFlowManagedRun) return;
            if (!_isRunning)
            {
                EditorApplication.update -= RecoveredRunWatchdog;
                return;
            }

            long now = NowMs();
            if (now < _nextRecoveryProbeAt)
                return;
            var runnerState = ProbeFrameworkRun(out _);
            if (runnerState == "active")
            {
                _recoveryInactiveObservations = 0;
                _nextRecoveryProbeAt = now + 1000;
                return;
            }
            if (runnerState == "inactive") _recoveryInactiveObservations++;
            _nextRecoveryProbeAt = now + 1000;
            if (_lastResults.cancelRequested && runnerState == "inactive")
            {
                FinalizeCancelledRun();
                return;
            }
            if (now >= _recoveryDeadline && (_recoveryInactiveObservations >= 3 || runnerState == "unknown"))
                MarkRecoveredRunOrphaned();
        }

        private void MarkFirstProgressObserved()
        {
            EditorApplication.update -= TestProgressWatchdog;
            if (_lastResults == null)
                return;
            _lastResults.firstProgressObserved = true;
            _lastResults.watchdogState = "progress_observed";
            _lastResults.suspectedStuck = false;
            _lastResults.failureSignature = string.Empty;
            _lastResults.nextAction = string.Empty;
        }

        private void TestProgressWatchdog()
        {
            if (IsFlowManagedRun) return;
            if (!_isRunning || _lastResults == null || _lastResults.firstProgressObserved)
            {
                EditorApplication.update -= TestProgressWatchdog;
                return;
            }
            long now = NowMs();
            if (!ApplyFirstProgressTimeout(_lastResults, now))
                return;

            EditorApplication.update -= TestProgressWatchdog;
            ReportTestFailure("first-progress-timeout", reason: _lastResults.failureSignature);
            PersistSnapshot();
            try
            {
                RequestCancel(force: true);
            }
            catch (Exception ex)
            {
                AddCleanupError("first-progress-watchdog", ex);
                _pendingTerminalStatus = "aborted";
                FinalizeCancelledRun();
            }
        }

        internal static bool ApplyFirstProgressTimeout(TestRunResultPayload payload, long now)
        {
            if (payload == null || payload.firstProgressObserved || now < payload.firstProgressDeadlineAt)
                return false;
            payload.suspectedStuck = true;
            payload.watchdogState = "first_progress_timeout";
            payload.failureSignature = "FlowYamlClient.FirstProgressTimeout";
            payload.nextAction = "Inspect unity_hang_status; UPilot requested bounded Test Runner cancellation and cleanup.";
            payload.lastProgressAt = now;
            return true;
        }

        private string ProbeFrameworkRun(out object runner)
        {
            runner = null;
            Exception observationFailure = null;
            try
            {
                Type apiType = !ReferenceEquals(_activeApi, null) ? _activeApi.GetType() : FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
                _lastResults.runnerState = ResolveRunnerAdapter(apiType).Probe(_activeRunGuid, out runner, out var diagnostic);
                _lastResults.recoveryDiagnostic = diagnostic;
            }
            catch (Exception ex)
            {
                _lastResults.runnerState = "unknown";
                observationFailure = ex;
                _lastResults.recoveryDiagnostic = ex.GetType().Name + ": " + ex.Message;
            }
            if (_lastResults.runnerState == "unknown")
            {
                ReportTestFailure("runner-observation", observationFailure, _lastResults.recoveryDiagnostic);
                string error = "runner-observation: " + _lastResults.recoveryDiagnostic;
                if (!_lastResults.cleanupErrors.Contains(error)) _lastResults.cleanupErrors.Add(error);
            }
            else
            {
                ResolveCleanupErrors(_lastResults, "runner-observation");
            }
            return _lastResults.runnerState;
        }

        private static bool IsNonTerminal(string status)
        {
            return status == "started" || status == "running" || status == "running_recovered"
                || status == "cancel_requested" || status == "stopping" || status == "cleanup";
        }

        private void SaveSnapshot(TestRunResultPayload snapshot, bool active, bool clearActive)
        {
            if (snapshot?.flowOwner != null)
                throw new InvalidOperationException("FLOW_NATIVE_ASYNC_STORE_REQUIRED");
            var saver = SnapshotSaverForTests;
            if (saver != null) saver(snapshot, active, clearActive);
            else UPilotTestRunStore.Save(RunPersistenceDirectory, snapshot, active, clearActive);
        }

        private void PersistSnapshot(bool clearActivePointer = false)
        {
            if (IsFlowManagedRun)
            {
                FreezePendingFlowEvidence();
                return;
            }
            if (_lastResults == null || string.IsNullOrWhiteSpace(_lastResults.runGuid ?? _activeRunGuid)) return;
            _lastResults.runGuid = _lastResults.runGuid ?? _activeRunGuid;
            var candidate = _lastResults.ShallowCopyForPersistence();
            ResolveCleanupErrors(candidate, "persistence");
            candidate.persistenceError = "";
            try
            {
                SaveSnapshot(candidate, _isRunning || IsNonTerminal(candidate.status), clearActivePointer);
                _lastResults.snapshotSequence = candidate.snapshotSequence;
                _lastResults.persistenceError = "";
                _lastResults.cleanupErrors = candidate.cleanupErrors;
                _lastResults.cleanupErrorHistory = candidate.cleanupErrorHistory;
            }
            catch (Exception ex)
            {
                _lastResults.snapshotSequence = Math.Max(_lastResults.snapshotSequence, candidate.snapshotSequence);
                _lastResults.persistenceError = ex.GetType().Name + ": " + ex.Message;
                AddCleanupError("persistence", ex);
            }
        }

        private static TestRunResultPayload LoadPersistedSnapshot(string runGuid)
        {
            try
            {
                string path = GetRunPath(runGuid);
                return UPilotTestRunStore.Read(path);
            }
            catch
            {
                return null;
            }
        }

        private static string GetRunPath(string runGuid)
        {
            string safeName = new string((runGuid ?? string.Empty)
                .Where(character => char.IsLetterOrDigit(character) || character == '-' || character == '_')
                .ToArray());
            return Path.Combine(PersistenceDirectory, $"{safeName}.json");
        }

        private static string ReadPointer(string path)
        {
            try { return File.Exists(path) ? UPilotTestRunStore.ReadSharedText(path).Trim() : string.Empty; }
            catch { return string.Empty; }
        }

        public class TestCallbackProxy : DispatchProxy
        {
            private UPilotTestService _service;
            private string _runGuid;
            private string _domain;

            public void Initialize(UPilotTestService service, string runGuid, string domain)
            {
                _service = service;
                _runGuid = runGuid;
                _domain = domain;
            }

            internal void BindRun(string runGuid) { _runGuid = runGuid; }

            protected override object Invoke(MethodInfo targetMethod, object[] args)
            {
                if (_service != Instance || _domain != CallbackDomain || string.IsNullOrEmpty(_runGuid)
                    || _runGuid != _service._activeRunGuid) return null;
                if ((targetMethod?.Name == "TestStarted" || targetMethod?.Name == "TestFinished")
                    && args != null && args.Length > 0)
                {
                    var test = targetMethod.Name == "TestFinished" ? GetProperty(args[0], "Test") : args[0];
                    if (!Convert.ToBoolean(GetProperty(test, "IsSuite") ?? false))
                    {
                        var selected = _service._lastResults?.selectedLeafIdentities;
                        var unique = Convert.ToString(GetProperty(test, "UniqueName"));
                        if (selected != null && selected.Length > 0 && !selected.Contains(unique)) return null;
                    }
                }
                switch (targetMethod?.Name)
                {
                    case "RunStarted":
                        _service.OnRunStarted();
                        break;
                    case "RunFinished":
                        if (!MatchesSelection(args != null && args.Length > 0 ? args[0] : null,
                                _service._lastResults?.selectedLeafIdentities))
                        {
                            _service._lastResults.recoveryDiagnostic = "Ignored RunFinished with a different test selection.";
                            return null;
                        }
                        _service.OnRunFinished(args != null && args.Length > 0 ? args[0] : null);
                        break;
                    case "TestStarted":
                        _service.OnTestStarted(args != null && args.Length > 0 ? args[0] : null);
                        break;
                    case "TestFinished":
                        _service.OnTestFinished(args != null && args.Length > 0 ? args[0] : null);
                        break;
                }
                return null;
            }

            private static bool MatchesSelection(object result, string[] selected)
            {
                if (result == null) return false;
                if (selected == null || selected.Length == 0) return true;
                var children = GetProperty(result, "Children") as IEnumerable;
                if (children != null)
                    foreach (var child in children)
                        if (!MatchesSelection(child, selected)) return false;
                var test = GetProperty(result, "Test");
                return Convert.ToBoolean(GetProperty(test, "IsSuite") ?? false)
                    || selected.Contains(Convert.ToString(GetProperty(test, "UniqueName")));
            }
        }

    }
}
