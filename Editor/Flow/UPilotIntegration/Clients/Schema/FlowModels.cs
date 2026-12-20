using System;
using System.Collections.Generic;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Execution phase for a step.
    /// </summary>
    public enum StepPhase
    {
        Setup,
        Main,
        Teardown,
    }

    /// <summary>
    /// Condition expression type.
    /// </summary>
    public enum ConditionType
    {
        Exists,
        NotExists,
    }

    /// <summary>
    /// Loop execution behavior.
    /// </summary>
    public enum ExecutableStepKind
    {
        Action,
        Loop,
    }

    /// <summary>
    /// Headed runner mode.
    /// </summary>
    public enum HeadedRunMode
    {
        Continuous,
        Step,
    }

    /// <summary>
    /// Headed runner state.
    /// </summary>
    public enum HeadedRunnerState
    {
        Idle,
        Running,
        Paused,
        Failed,
        Stopped,
    }

    /// <summary>
    /// Headed failure policy.
    /// </summary>
    public enum HeadedFailurePolicy
    {
        Pause,
        Continue,
    }

    /// <summary>
    /// Runtime options for a test run.
    /// </summary>
    [Serializable]
    public sealed class FlowRunOptions
    {
        public bool Headed = true;
        internal int? DefaultTimeoutOverride;
        public int DefaultTimeoutMs { get => DefaultTimeoutOverride ?? UPilotFlowSchema.DefaultStepTimeoutMs; set => DefaultTimeoutOverride = value; }
        public bool DebugOnFailure = true;
        public string ReportOutputPath = UPilotOutputPaths.FlowReports;
        // Empty: reference original captures. A nonempty path explicitly requests image copies.
        public string ScreenshotPath = "";
        public bool StopOnFirstFailure;
        public bool ContinueOnStepFailure;
        public bool ScreenshotOnFailure = true;
        public bool RequireOfficialHost = false;
        public bool RequireOfficialPointerDriver = false;
        public bool RequireInputSystemKeyboardDriver = false;



        /// <summary>Human-readable owner such as direct, cli, test-runner, or mcp.</summary>
        public string ExecutionSource = "direct";

        /// <summary>Unattended callers must never wait forever for a manual resume.</summary>
        public bool Unattended;

        /// <summary>Failure-pause deadline for unattended runs. Zero disables the deadline.</summary>
        public int PauseTimeoutMs = 30000;

        /// <summary>manual, auto_abort, or auto_resume.</summary>
        public string PauseTimeoutPolicy = "auto_abort";

        /// <summary>
        /// Enables verbose per-step and per-action logging to the Unity Console.
        /// </summary>
        public bool EnableVerboseLog = false;
        public string LogLevel;

        /// <summary>
        /// Optional delay applied before each step action starts.
        /// This is useful when debugging highlighted elements and simulated input.
        /// </summary>
        public int PreStepDelayMs = 0;

        /// <summary>
        /// When true, RunFileAsync generates single_reports.md after each case.
        /// Suite runs disable this to avoid overwriting.        /// </summary>
        public bool GenerateSingleReport;

        /// <summary>
        /// 当前用例在批次中的索引（从 1 开始）。仅用于日志/报告展示。
        /// </summary>
        public int CaseIndex = 0;

        /// <summary>
        /// 批次中用例总数。仅用于日志/报告展示。
        /// </summary>
        public int TotalCases = 0;

        /// <summary>
        /// Creates a defensive copy.
        /// </summary>
        public FlowRunOptions Clone()
        {
            return new FlowRunOptions
            {
                Headed = Headed,
                DefaultTimeoutOverride = DefaultTimeoutOverride,
                DebugOnFailure = DebugOnFailure,
                ReportOutputPath = ReportOutputPath,
                ScreenshotPath = ScreenshotPath,
                StopOnFirstFailure = StopOnFirstFailure,
                ContinueOnStepFailure = ContinueOnStepFailure,
                ScreenshotOnFailure = ScreenshotOnFailure,
                RequireOfficialHost = RequireOfficialHost,
                RequireOfficialPointerDriver = RequireOfficialPointerDriver,
                RequireInputSystemKeyboardDriver = RequireInputSystemKeyboardDriver,
                ExecutionSource = ExecutionSource,
                Unattended = Unattended,
                PauseTimeoutMs = PauseTimeoutMs,
                PauseTimeoutPolicy = PauseTimeoutPolicy,
                EnableVerboseLog = EnableVerboseLog,
                LogLevel = LogLevel,
                PreStepDelayMs = PreStepDelayMs,
                GenerateSingleReport = GenerateSingleReport,
                CaseIndex = CaseIndex,
                TotalCases = TotalCases,
            };
        }

        /// <summary>
        /// Validates the option object.
        /// </summary>
        public void Validate()
        {
            if (LogLevel != null && LogLevel != "Debug" && LogLevel != "Info" && LogLevel != "Warning" && LogLevel != "Error" && LogLevel != "Exception")
                throw new UPilotFlowException(ErrorCodes.FlowRunOptionsInvalid, "LogLevel 必须为 Debug、Info、Warning、Error 或 Exception");
            if (DefaultTimeoutMs <= 0)
            {
                throw new UPilotFlowException(ErrorCodes.FlowRunOptionsInvalid, "DefaultTimeoutMs 超出允许范围");
            }

            if (string.IsNullOrWhiteSpace(ReportOutputPath))
            {
                throw new UPilotFlowException(ErrorCodes.FlowRunOptionsInvalid, "输出目录不能为空");
            }


            if (PreStepDelayMs < 0 || PreStepDelayMs > 60000)
            {
                throw new UPilotFlowException(ErrorCodes.FlowRunOptionsInvalid, "PreStepDelayMs 超出允许范围");
            }

            if (PauseTimeoutMs < 0)
            {
                throw new UPilotFlowException(ErrorCodes.FlowRunOptionsInvalid, "PauseTimeoutMs 超出允许范围");
            }


            if (PauseTimeoutPolicy != "manual"
                && PauseTimeoutPolicy != "auto_abort"
                && PauseTimeoutPolicy != "auto_resume")
            {
                throw new UPilotFlowException(ErrorCodes.FlowRunOptionsInvalid, "PauseTimeoutPolicy 必须为 manual、auto_abort 或 auto_resume");
            }
        }
    }

    /// <summary>
    /// Compiled plan ready for execution.
    /// </summary>
    [Serializable]
    public sealed class ExecutionPlan
    {
        public string CaseName;
        public List<ExecutableStep> Steps = new List<ExecutableStep>();
        public int DefaultTimeoutMs;
        public string SourcePath;
        public List<CompileDiagnostic> Diagnostics = new List<CompileDiagnostic>();
    }

    /// <summary>
    /// Compiled step ready for execution.
    /// </summary>
    [Serializable]
    public sealed class ExecutableStep
    {
        public string StepId = Guid.NewGuid().ToString("N");
        public string DisplayName;
        public string ActionName;
        public SelectorExpression Selector;
        public Dictionary<string, string> Parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        public int TimeoutMs;
        public bool ContinueOnFailure;
        public ConditionExpression Condition;
        public StepPhase Phase;
        public int IterationIndex;
        public ExecutableStepKind Kind = ExecutableStepKind.Action;
        public LoopExpression Loop;
    }

    /// <summary>
    /// Compiled loop step body.
    /// </summary>
    [Serializable]
    public sealed class LoopExpression
    {
        public ConditionExpression Condition;
        public List<ExecutableStep> Steps = new List<ExecutableStep>();
        public int MaxIterations = 1000;
    }

    /// <summary>
    /// Compiled conditional expression.
    /// </summary>
    [Serializable]
    public sealed class ConditionExpression
    {
        public ConditionType Type = ConditionType.Exists;
        public SelectorExpression SelectorExpression;
    }

    /// <summary>
    /// Wait options for element lookups.
    /// </summary>
    [Serializable]
    public sealed class WaitOptions
    {
        public int TimeoutMs;
        public int PollIntervalMs = 16;
        public bool RequireVisible = true;
    }

    /// <summary>
    /// Result of an element lookup.
    /// </summary>
    public sealed class FindResult
    {
        public VisualElement Element;
        public int? FoundAtMs;
    }

    /// <summary>
    /// Reporter configuration.
    /// </summary>
    [Serializable]
    public sealed class ReporterOptions
    {
        public string ReportRootPath;
        public string ScreenshotRootPath;
        public string SuiteName;
    }

    /// <summary>
    /// Parsed command-line options.
    /// </summary>
    [Serializable]
    public sealed class CliOptions
    {
        public string TestFilter;
        public string YamlPath;
        public string YamlDirectory;
        public bool Headed = true;
        public string ReportPath = UPilotOutputPaths.FlowReports;
        public bool ScreenshotOnFailure = true;
        public string ScreenshotPath;
        public bool Nographics;
        internal int? DefaultTimeoutOverride;
        public int DefaultTimeoutMs { get => DefaultTimeoutOverride ?? UPilotFlowSchema.DefaultStepTimeoutMs; set => DefaultTimeoutOverride = value; }
        public bool StopOnFirstFailure;
        public bool ContinueOnStepFailure;
        public bool RequireOfficialHost;
        public bool RequireOfficialPointerDriver;
        public bool RequireInputSystemKeyboardDriver;
        public bool EnableVerboseLog = false;
        public string LogLevel;
        public int PreStepDelayMs;
        public string ParsedAtUtc;
    }

    /// <summary>
    /// Highlight state used by the headed overlay.
    /// </summary>
    public sealed class HighlightState
    {
        public VisualElement TargetElement;
        public string HighlightColor = "rgba(255,0,0,0.20)";
        public string OutlineColor = "#FF0000";
        public int OutlineWidthPx = 2;
        public bool IsVisible;
    }

    /// <summary>
    /// Optional hook for windows that want to rebuild their test UI before a run starts.
    /// </summary>
    public interface IUPilotFlowTestHostWindow
    {
        void PrepareForAutomatedTest();
    }
}
