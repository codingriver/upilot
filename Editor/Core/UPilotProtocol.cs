// -----------------------------------------------------------------------
// UPilot Editor — https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

[assembly: InternalsVisibleTo("UPilot.Editor.Tests")]

namespace CodingRiver.UPilot
{
    [Serializable]
    public class BridgeEnvelope
    {
        public string id;
        public string type;
        public string name;
        public string sessionId;
        public string protocolVersion = "1.0";
        public long timestamp;
    }

    [Serializable]
    public class HelloPayload
    {
        public int identityContractVersion;
        public bool supportsSoftRestart;
        public int bridgeReadyContractVersion;
        public int readyBudgetMs;
        public int heartbeatIntervalMs;
        public string bridgeVersion;
        public string unityVersion;
        public string projectPath;
        public string platform;
        public int processId;
        public long processCreatedAt;
        public string processRole;
    }

    [Serializable]
    public class MaintenanceInitializationPayload
    {
        public bool recoveryChecked;
        public long checkedAt;
        public string storageError;
        public string source;
    }

    [Serializable]
    public class HeartbeatPayload
    {
        public string uStatus;
        public UStatusSnapshot unityState;
        // v3 Unity-only authority; preceding fields are read-only v1 compatibility projections.
        public string uStatusName;
        public UStatusSnapshot uStatusSnapshot;
        public RuntimeSettingsPayload runtimeSettings;
        public CompileEvidencePayload compileEvidence;
        public int heartbeatIntervalMs;
        public PlayModeTransitionRecord playModeTransition;
        public CodingRiver.UPilot.Flow.FlowResetSnapshot flowReset;
        public CodingRiver.UPilot.Flow.FlowDeadlineSnapshot flowDeadline;
        public int stateContractVersion;
        public string projectId;
        public string producerEpoch;
        public long sequence;
        public string snapshotId;
        public string transition;
        public long observedAt;
        public bool connected;
        public bool authoritative;
        public bool isStale;
        public bool ready;
        public bool blocked;
        public string blockedReason;
        public string nextAction;
        public string source;
        public string sessionId;
        public long updatedAt;
        public long contextUpdatedAt;
        public string playModeState;
        public bool isPlaying;
        public bool isPaused;
        public bool isCompiling;
        public bool isUpdating;
        public MaintenanceInitializationPayload maintenanceInitialization;
        public string compileStatus;
        public string compilePhase;
        public string compileEvidenceUnavailableReason;
        public CompileStartupObservationPayload compileStartupObservation;
        public string compileRequestId;
        public string compileOperationId;
        public string originatingCommandRequestId;
        public string writeBatchId;
        public string compileOrigin;
        public bool terminal;
        public bool verificationPending;
        public bool errorsVerified;
        public long lastCompileRequestedAt;
        public long lastCompileStartedAt;
        public long lastCompilerFinishedAt;
        public long lastCompileVerifiedAt;
        public long lastTerminalCompileAt;
        public string reloadId;
        public bool domainReloadObserved;
        public string pendingWriteBatchId;
        public long writeBatchCreatedAt;
        public string compileDeferredReason;
        public long compileStartedAt;
        public long compileFinishedAt;
        public long lastProgressAt;
        public string activeScene;
        public long lastMainThreadPumpAt;
        public int mainThreadQueueDepth;
        public string lastDequeuedCommandId;
        public int processId;
        public long processCreatedAt;
    }

    [Serializable]
    public class EditorContextPayload : HeartbeatPayload { }

    [Serializable]
    public sealed class RuntimeSettingsPayload
    {
        public int version = 1;
        public bool debugWireLogs;
        public string userSettingsJson;
        public string userSettingsPath;
        public string projectSettingsJson;
        public bool projectSettingsValid = true;
        public string projectSettingsError = "";
    }

    /// <summary>session.hello 成功时服务端 payload（含 MCP 显示名与监听地址）。</summary>
    [Serializable]
    public class HelloAckPayload
    {
        public int sourceRuntimeContractVersion, registryVersion;
        public int moduleViewProtocolVersion;
        public string[] coreTools;
        public bool accepted;
        public int identityContractVersion;
        public int bridgeReadyContractVersion;
        public int readyBudgetMs;
        public string verificationLevel;
        public string rejectionCode;
        public string rejectionReason;
        public int heartbeatIntervalMs;
        public string mcpLabel;
        public string mcpHost;
        public int mcpPort;
        /// <summary>MCP Python 进程当前工作目录绝对路径（通常为 Cursor 打开的仓库根目录）。</summary>
        public string mcpWorkingDirectory;
        public string serverLifecycleId;
        // Existing version_payload field, used to correlate the ACK with verified launch evidence.
        public string server_instance_id;
        public int server_pid;
        public string configured_project_path;
        public string server_version, protocol_version, build_channel, build_commit;
        public long server_started_at_ms;
        public string server_entry_path, server_module_root, server_install_source;
        public string python_version, python_executable, python_base_executable, python_venv_path;
    }

    [Serializable]
    public class HelloAckMessage
    {
        public string id;
        public string type;
        public string name;
        public HelloAckPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class HelloMessage
    {
        public string id;
        public string type;
        public string name;
        public HelloPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion = "1.0";
    }

    [Serializable]
    public class HeartbeatMessage
    {
        public string id;
        public string type;
        public string name;
        public EditorExecutionStatePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion = "1.0";
    }

    [Serializable]
    public class OperationTimingPayload
    {
        public long queueMs;
        public long bridgeMs;
        public long unityExecutionMs;
        public long serializationMs;
    }

    [Serializable]
    public class ResultMessage<TPayload>
    {
        public string id;
        public string type = "result";
        public string name;
        public TPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion = "1.0";
        public OperationTimingPayload timing;
        public EditorContextPayload context;
    }

    [Serializable]
    public class EventMessage<TPayload>
    {
        public string id;
        public string type = "event";
        public string name;
        public TPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion = "1.0";
    }

    [Serializable]
    public class BridgeOversizeEventPayload
    {
        public string sourceEvent;
        public long actualBytes;
        public long limitBytes;
    }

    [Serializable]
    public class SourceSpanPayload
    {
        public int start;
        public int length;
        public int end;
        public int line;
        public int column;
        public int endLine;
        public int endColumn;
    }

    [Serializable]
    public class ExecutionDiagnosticPayload
    {
        public string code;
        public string message;
        public string severity;
        public SourceSpanPayload sourceSpan;
    }

    [Serializable]
    public class ErrorDetailPayload
    {
        public string commandId;
        public string commandName;
        public string resultTypeName;
        public string resultMode;
        public long actualBytes;
        public long limitBytes;
        public string outcome;
        public bool replayAttempted;
        public bool responseTruncated;
        public bool commandSubmitted;
        public bool stateObserved;
        public bool changed;
        public int writeCount;
        public bool importDeferred;
        public string[] changedPaths = Array.Empty<string>();
        public string[] deletedPaths = Array.Empty<string>();
        public string stage;
        public string blockedReason;
        public string nextAction;
        public bool sideEffectsMayHaveOccurred;
        public bool runnerStartAttempted;
        public string dirtyScenePolicy;
        public string dirtySceneAction;
        public ScenePreparationResultPayload scenePreparation;
        public int dirtySceneCount;
        public TestDirtyScenePayload[] dirtyScenes = Array.Empty<TestDirtyScenePayload>();
        public string sessionId;
        public SourceSpanPayload sourceSpan;
        public ExecutionDiagnosticPayload[] diagnostics = Array.Empty<ExecutionDiagnosticPayload>();
        public string[] candidates = Array.Empty<string>();
        public CSharpExecutionDiagnosticsPayload executionDiagnostics;
        public string[] cleanupDiagnostics = Array.Empty<string>();
        public CodingRiver.UPilot.Execution.ExecutionResourceDiagnostic[] resourceDiagnostics =
            Array.Empty<CodingRiver.UPilot.Execution.ExecutionResourceDiagnostic>();
        public int resourceDiagnosticsDroppedCount;
        public string resource;
        public long limit;
        public string metric;
        public long actual;
        public SourceSpanPayload lastCompletedSpan;
        public int used;
        public string requestedTypeName;
        public TestListResultPayload selection;
        public string exceptionType;
        public string exceptionMessage;
        public string wrapperExceptionType;
        public string stackTrace;
    }

    [Serializable]
    public class ErrorPayload
    {
        public string code;
        public string message;
        public ErrorDetailPayload detail;
    }

    [Serializable]
    public class ErrorMessage
    {
        public string id;
        public string type = "error";
        public string name;
        public ErrorPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion = "1.0";
        public OperationTimingPayload timing;
        public EditorContextPayload context;
    }

    [Serializable]
    public class DomainReloadPayload
    {
        public string uStatus;
        public UStatusSnapshot unityState;
        // v3 Unity-only authority; preceding fields are read-only v1 compatibility projections.
        public string uStatusName;
        public UStatusSnapshot uStatusSnapshot;
        public string phase; // "starting" or "completed"
        public bool isCompiling;
        public bool isUpdating;
        public MaintenanceInitializationPayload maintenanceInitialization;
        public string playModeState;
        public string compilePhase;
        public string compileRequestId;
    }

    [Serializable]
    public class CompileRequestMessage
    {
        public string id;
        public string type;
        public string name;
        public CompileRequestPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class CompileRequestPayload
    {
        public string requestId;
        public string writeBatchId;
        public long writeBatchCreatedAt;
    }

    [Serializable]
    public class CompileAcceptedPayload
    {
        public bool accepted;
        public string compileRequestId;
        public string compileOperationId;
        public string writeBatchId;
    }

    [Serializable]
    public class CompileStatusPayload
    {
        public string requestId;
        public string status;
        public int errorCount;
        public int warningCount;
        public long startedAt;
        public long finishedAt;
    }

    [Serializable]
    public class CompileErrorItemPayload
    {
        public string assemblyName;
        public string file;
        public int line;
        public int column;
        public string message;
        public string severity;
    }

    [Serializable]
    public sealed class CompileStartupObservationPayload
    {
        // This observation can coexist with a historical compile from another Editor.
        public string projectPath, producerEpoch, evidenceUnavailableReason;
        public int processId;
        public long processCreatedAt;
        public long observedAt;
        public bool isCompiling;
        public bool isUpdating;
        public bool scriptCompilationFailed;
    }

    [Serializable]
    public class CompileErrorsPayload
    {
        public string unityCompileCycleId;
        public CompileEvidencePayload compileEvidence;
        public string evidenceUnavailableReason;
        public CompileStartupObservationPayload startupObservation;
        public string requestId;
        public string compileOperationId;
        public string writeBatchId;
        public long writeBatchCreatedAt;
        public string compileOrigin;
        public string status;
        public string phase;
        public bool terminal;
        public bool verificationPending;
        public bool errorsVerified;
        public int total;
        public int warningCount;
        public bool warningDetailsAvailable;
        public bool warningsTruncated;
        public long startedAt;
        public long finishedAt;
        public long lastProgressAt;
        public long lastCompileRequestedAt;
        public long lastCompileStartedAt;
        public long lastCompilerFinishedAt;
        public long lastCompileVerifiedAt;
        public long lastTerminalCompileAt;
        public string reloadId;
        public bool domainReloadObserved;
        public List<CompileErrorItemPayload> errors = new();
        public List<CompileErrorItemPayload> warnings = new();
    }

    /// <summary>MCP-initiated compile lifecycle (explicit compile.started / compile.finished events).</summary>
    [Serializable]
    public class CompileLifecyclePayload
    {
        public string phase;
        public string requestId;
        public string source;
        public long startedAt;
        public long finishedAt;
        public int errorCount;
        public int warningCount;
        public long durationMs;
    }

    /// <summary>Any script compilation via CompilationPipeline (editor UI or MCP).</summary>
    [Serializable]
    public class CompilePipelinePayload
    {
        public string phase;
        public string source;
        public long startedAt;
        public long durationMs;
    }

    [Serializable]
    public class CompileWaitMessage
    {
        public string id;
        public string type;
        public string name;
        public CompileWaitPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class CompileErrorsGetMessage
    {
        public CompileErrorsGetPayload payload;
    }

    [Serializable]
    public class CompileErrorsGetPayload
    {
        public bool includeWarnings;
    }

    [Serializable]
    public class CompileWaitPayload
    {
        public int timeoutMs = 300000;
    }

    [Serializable]
    public class EditorDelayMessage
    {
        public string id;
        public string type;
        public string name;
        public EditorDelayPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class EditorDelayPayload
    {
        public int delayMs;
    }

    [Serializable]
    public class EditorWindowCloseMessage
    {
        public string id;
        public string type;
        public string name;
        public EditorWindowClosePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class EditorWindowClosePayload
    {
        public string instanceId;
        public string domainGeneration;
        public string closeMode = "requestUserClose";
        public string windowTitle;
        public string matchMode;
    }

    [Serializable]
    public class EditorWindowCloseResultPayload
    {
        public string commandId;
        // SceneView mutations retain this bounded observation in-process so a
        // caller that lost the original response can query it without replaying
        // a setter. A reload intentionally yields recoveryRequired/unknown.
        public string observationStatus;
        public bool recoveryRequired;
        public string nextAction;
        public long observationUpdatedAtUtcMs;
        public string instanceId;
        public string domainGeneration;
        public bool terminal = true;
        public bool waitingForModalUi;
        public bool discardRisk;
        public bool closeVerified;
        public long windowHandle;
        public string mappingEvidence;
        public bool ok;
        public string state;
        public string deniedReason;
        public string matchedTitle;
        public string matchedTypeName;
        public string matchedFullTypeName;
        public float windowWidth;
        public float windowHeight;
        public bool multipleMatches;
        public bool changed;
        public int writeCount;
        public bool maximized;
        public bool commandSubmitted;
        public bool stateObserved;
        public bool confirmed;
        public bool authoritative;
        public bool isStale;
        public bool sideEffectsMayHaveOccurred;
        public string requestedState;
        public string observedState;
        public WindowRectPayload originalRect;
        public WindowRectPayload observedRect;
    }

    [Serializable]
    public class WindowRectPayload
    {
        public float x;
        public float y;
        public float width;
        public float height;
    }

    [Serializable]
    public class EditorWindowSetRectMessage
    {
        public string id;
        public string type;
        public string name;
        public EditorWindowSetRectPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class EditorWindowSetRectPayload
    {
        public string instanceId;
        public string domainGeneration;
        public string fullTypeName;
        public string windowTitle;
        public string matchMode;
        public float x;
        public float y;
        public float width;
        public float height;
    }

    [Serializable]
    public class EditorWindowOpenMessage
    {
        public string id;
        public string type;
        public string name;
        public EditorWindowOpenPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class EditorWindowOpenPayload
    {
        public string typeName;
    }

    [Serializable]
    public class EditorWindowFocusMessage
    {
        public string id;
        public string type;
        public string name;
        public EditorWindowFocusPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class EditorWindowFocusPayload
    {
        public string instanceId;
        public string domainGeneration;
    }

    [Serializable]
    public class SceneViewSetMaximizedMessage
    {
        public string id;
        public string type;
        public string name;
        public SceneViewSetMaximizedPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class SceneViewSetMaximizedPayload
    {
        public string instanceId;
        public string domainGeneration;
        public bool maximized;
        public bool hasExpectedCurrentMaximized;
        public bool expectedCurrentMaximized;
    }

    [Serializable]
    public class SceneViewCommandStatusMessage
    {
        public string id;
        public string type;
        public string name;
        public SceneViewCommandStatusPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class SceneViewCommandStatusPayload
    {
        public string commandId;
    }

    [Serializable]
    public class UIToolkitScrollbarDragMessage
    {
        public string id;
        public string type;
        public string name;
        public UIToolkitScrollbarDragPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class UIToolkitScrollbarDragPayload
    {
        public string targetWindow;
        public string scrollViewElementName;
        /// <summary>Optional nested path; when set, resolves outer→inner ScrollViews (same format as uitoolkit.scroll).</summary>
        public string scrollViewNamePath;
        public string scrollbarAxis;
        public float normalizedThumbPosition;
        public int dragSteps;
    }

    [Serializable]
    public class UIToolkitScrollbarDragResultPayload
    {
        public bool ok;
        public string state;
        public float scrollOffsetX;
        public float scrollOffsetY;
    }

    [Serializable]
    public class PlayModeSetMessage
    {
        public string id;
        public string type;
        public string name;
        public PlayModeSetPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class PlayModeSetPayload
    {
        public string action;
        public string requestId;
        public string operationId;
        public string toolName;
    }

    [Serializable]
    public class PlayModeChangedPayload
    {
        public string state;
        public PlayModeTransitionRecord transition;
    }

    [Serializable]
    public class EditorStatePayload
    {
        public string uStatus;
        public UStatusSnapshot unityState;
        // v3 Unity-only authority; preceding fields are read-only v1 compatibility projections.
        public string uStatusName;
        public UStatusSnapshot uStatusSnapshot;
        public CompileEvidencePayload compileEvidence;
        public string compileEvidenceUnavailableReason;
        public CompileStartupObservationPayload compileStartupObservation;
        public bool connected;
        public bool authoritative;
        public bool isStale;
        public bool ready;
        public bool blocked;
        public string blockedReason;
        public string nextAction;
        public string source;
        public string sessionId;
        public long updatedAt;
        public bool isCompiling;
        public bool isUpdating;
        public MaintenanceInitializationPayload maintenanceInitialization;
        public string compileStatus;
        public string compilePhase;
        public string playModeState;
        public string activeScene;
    }

    /// <summary>
    /// Authoritative, full Editor/compile snapshot produced only by Unity.
    /// The server may add receive-time freshness metadata but must not invent
    /// Unity lifecycle facts.
    /// </summary>
    [Serializable]
    public class EditorExecutionStatePayload : EditorContextPayload
    {
        public int errorCount;
        public int warningCount;
        public bool preReloadPublishFailed;
    }

    [Serializable]
    public class MouseEventMessage
    {
        public string id;
        public string type;
        public string name;
        public MouseEventPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class MouseEventPayload
    {
        public bool escapeGenericMenu;
        public string windowInstanceId;
        public string action;
        public string button;
        public float x;
        public float y;
        public string[] modifiers;
        public float scrollDeltaX;
        public float scrollDeltaY;
        public string elementName;
        public int elementIndex = -1;
    }

    [Serializable]
    public class GenericOkPayload
    {
        public WindowInputEvidence input;
        public bool ok;
        public string state;
        public string status;
        public bool changed;
        public int writeCount;
        public string commandId;
        public bool stateObserved;
        public string requestedState;
        public string observedState;
        public bool blocked;
        public string blockedReason;
        public string nextAction;
        public string playModeState;
        public string compilePhase;
        public bool commandSubmitted;
        public bool confirmed;
        public bool authoritative;
        public bool isStale;
    }

    [Serializable]
    public class GenericOkEnvelope
    {
        public string id;
        public string type;
        public string name;
        public GenericOkPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class KeyboardEventMessage
    {
        public string id;
        public string type;
        public string name;
        public KeyboardEventPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class KeyboardEventPayload
    {
        public bool escapeGenericMenu;
        public string windowInstanceId;
        public string action;    // keydown, keyup, keypress, type
        public string keyCode;   // Unity KeyCode name (e.g. "A", "Return", "Space")
        public char character;   // single character (for keydown with specific char)
        public string text;      // text to type (for "type" action)
        public string[] modifiers; // shift, ctrl/control, alt, cmd/command
    }

    [Serializable]
    public class UIToolkitDumpMessage
    {
        public string id;
        public string type;
        public string name;
        public UIToolkitDumpPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class UIToolkitDumpPayload
    {
        public string targetWindow;
        public int maxDepth = 10;
    }

    [Serializable]
    public class UIToolkitQueryMessage
    {
        public string id;
        public string type;
        public string name;
        public UIToolkitQueryPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class UIToolkitQueryPayload
    {
        public string targetWindow;
        public string nameFilter;
        public string classFilter;
        public string typeFilter;
        public string textFilter;
    }

    [Serializable]
    public class UIToolkitEventMessage
    {
        public string id;
        public string type;
        public string name;
        public UIToolkitEventPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class UIToolkitEventPayload
    {
        public string targetWindow;
        public string eventType;
        public string elementName;
        public int elementIndex = -1;
        public string keyCode;
        public string character;
        public int mouseButton;
        public float mouseX;
        public float mouseY;
        public float wheelDeltaX;
        public float wheelDeltaY;
        public string[] modifiers;
    }

    [Serializable]
    public class UIToolkitElementInfo
    {
        public int index;
        public int parentIndex;
        public int depth;
        public string typeName;
        public string name;
        public string classes;
        public float worldBoundX;
        public float worldBoundY;
        public float worldBoundWidth;
        public float worldBoundHeight;
        public float localBoundX;
        public float localBoundY;
        public bool visible;
        public bool enabled;
        public int childCount;
        public string text;
        public string value;
        public string valueType;
        public bool interactable;
        public bool isFocused;
    }

    [Serializable]
    public class UIToolkitSetValueMessage
    {
        public string id;
        public string type;
        public string name;
        public UIToolkitSetValuePayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class UIToolkitSetValuePayload
    {
        public string targetWindow;
        public string elementName;
        public int elementIndex = -1;
        public string value;
    }

    [Serializable]
    public class UIToolkitInteractMessage
    {
        public string id;
        public string type;
        public string name;
        public UIToolkitInteractPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class UIToolkitInteractPayload
    {
        public string targetWindow;
        public string elementName;
        public int elementIndex = -1;
        public string action; // "click", "focus", "blur"
    }

    [Serializable]
    public class UIToolkitDumpResultPayload
    {
        public bool ok;
        public string targetWindow;
        public int totalElements;
        public List<UIToolkitElementInfo> elements = new();
    }

    [Serializable]
    public class UIToolkitQueryResultPayload
    {
        public bool ok;
        public int matchCount;
        public List<UIToolkitElementInfo> matches = new();
    }

    [Serializable]
    public class UIToolkitScrollMessage
    {
        public string id;
        public string type;
        public string name;
        public UIToolkitScrollPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class UIToolkitScrollPayload
    {
        public string targetWindow;
        public string elementName;
        public int elementIndex = -1;
        /// <summary>Nested ScrollView names from outer to inner, separated by | or / (M27 BL-07).</summary>
        public string scrollViewNamePath;
        public float scrollToX = -1;
        public float scrollToY = -1;
        public float deltaX;
        public float deltaY;
        public string mode = "absolute"; // "absolute" or "delta"
    }

    [Serializable]
    public class UIToolkitScrollResultPayload
    {
        public bool ok;
        public string state;
        public float scrollOffsetX;
        public float scrollOffsetY;
    }

    [Serializable]
    public class DragDropMessage
    {
        public string id;
        public string type;
        public string name;
        public DragDropPayload payload;
        public long timestamp;
        public string sessionId;
        public string protocolVersion;
    }

    [Serializable]
    public class DragDropPayload
    {
        public string sourceWindowInstanceId;
        public string targetWindowInstanceId;
        public string dragType;       // "asset", "gameobject", "custom"
        public float fromX;
        public float fromY;
        public float toX;
        public float toY;
        public string[] assetPaths;   // for dragType="asset"
        public ulong[] gameObjectIds;   // for dragType="gameobject" (EntityId wire ulong)
        public string customData;     // for dragType="custom"
        public string[] modifiers;
    }

    [Serializable]
    public class DragDropResultPayload
    {
        public bool ok;
        public string state;
        public string dragType;
        public string visualMode;     // DragAndDrop.visualMode.ToString()
    }

}
