using System;
using System.Collections.Generic;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>
    /// Well-known error codes used by CodingRiver.UPilot.Flow.
    /// </summary>
    public static class ErrorCodes
    {
        public const string AssertionFailed = "ASSERTION_FAILED";
        public const string ActionExecutionFailed = "ACTION_EXECUTION_FAILED";
        public const string ActionNameConflict = "ACTION_NAME_CONFLICT";
        public const string ActionNotFound = "ACTION_NOT_FOUND";
        public const string ActionNotRegistered = "ACTION_NOT_REGISTERED";
        public const string ActionParameterInvalid = "ACTION_PARAMETER_INVALID";
        public const string ActionParameterMissing = "ACTION_PARAMETER_MISSING";
        public const string ActionIndexOutOfRange = "ACTION_INDEX_OUT_OF_RANGE";
        public const string ActionOptionNotFound = "ACTION_OPTION_NOT_FOUND";
        public const string ActionTargetTypeInvalid = "ACTION_TARGET_TYPE_INVALID";
        public const string AttachmentLimitExceeded = "ATTACHMENT_LIMIT_EXCEEDED";
        public const string CliArgumentInvalid = "CLI_ARGUMENT_INVALID";
        public const string CliConfigFileInvalid = "CLI_CONFIG_FILE_INVALID";
        public const string CliExecutionError = "CLI_EXECUTION_ERROR";
        public const string CliFilterInvalid = "CLI_FILTER_INVALID";
        public const string CliReportPathInvalid = "CLI_REPORT_PATH_INVALID";
        public const string CliTestsFailed = "CLI_TESTS_FAILED";
        public const string DurationLiteralInvalid = "DURATION_LITERAL_INVALID";
        public const string ElementDisposedDuringQuery = "ELEMENT_DISPOSED_DURING_QUERY";
        public const string ElementNotVisible = "ELEMENT_NOT_VISIBLE";
        public const string ElementWaitTimeout = "ELEMENT_WAIT_TIMEOUT";
        public const string ExecutionPlanEmpty = "EXECUTION_PLAN_EMPTY";
        public const string FixtureContextNotReady = "FIXTURE_CONTEXT_NOT_READY";
        public const string FixtureRootMissing = "FIXTURE_ROOT_MISSING";
        public const string FixtureTeardownFailed = "FIXTURE_TEARDOWN_FAILED";
        public const string FixtureWindowCreateFailed = "FIXTURE_WINDOW_CREATE_FAILED";
        public const string FixtureYamlEmpty = "FIXTURE_YAML_EMPTY";
        public const string HostWindowOpenFailed = "HOST_WINDOW_OPEN_FAILED";
        public const string HostWindowTypeInvalid = "HOST_WINDOW_TYPE_INVALID";
        public const string HeadedEnvironmentUnsupported = "HEADED_ENVIRONMENT_UNSUPPORTED";
        public const string HeadedFileNotSelected = "HEADED_FILE_NOT_SELECTED";
        public const string HeadedInvalidTransition = "HEADED_INVALID_TRANSITION";
        public const string HeadedStateOutOfSync = "HEADED_STATE_OUT_OF_SYNC";
        public const string HeadedTargetInvalid = "HEADED_TARGET_INVALID";
        public const string InputSystemTestFrameworkUnavailable = "INPUT_SYSTEM_TEST_FRAMEWORK_UNAVAILABLE";
        public const string OfficialUiTestFrameworkUnavailable = "OFFICIAL_UI_TEST_FRAMEWORK_UNAVAILABLE";
        public const string ReportOutputUnavailable = "REPORT_OUTPUT_UNAVAILABLE";
        public const string ReportWriteFailed = "REPORT_WRITE_FAILED";
        public const string RootElementMissing = "ROOT_ELEMENT_MISSING";
        public const string ScreenshotArgumentInvalid = "SCREENSHOT_ARGUMENT_INVALID";
        public const string ScreenshotSaveFailed = "SCREENSHOT_SAVE_FAILED";
        public const string SelectorCompileError = "SELECTOR_COMPILE_ERROR";
        public const string SelectorEmpty = "SELECTOR_EMPTY";
        public const string SelectorInvalid = "SELECTOR_INVALID";
        public const string SelectorSyntaxInvalid = "SELECTOR_SYNTAX_INVALID";
        public const string ElementNotFound = "ELEMENT_NOT_FOUND";
        public const string StepExecutionException = "STEP_EXECUTION_EXCEPTION";
        public const string StepTimeout = "STEP_TIMEOUT";
        public const string TestCaseFileNotFound = "TEST_CASE_FILE_NOT_FOUND";
        public const string TestCasePathInvalid = "TEST_CASE_PATH_INVALID";
        public const string TestCaseSchemaInvalid = "TEST_CASE_SCHEMA_INVALID";
        public const string TestDataFileNotFound = "TEST_DATA_FILE_NOT_FOUND";
        public const string TestDataVariableMissing = "TEST_DATA_VARIABLE_MISSING";
        public const string TestLoopLimitExceeded = "TEST_LOOP_LIMIT_EXCEEDED";
        public const string FlowRunOptionsInvalid = "TEST_OPTIONS_INVALID";
        public const string TestRunAborted = "TEST_RUN_ABORTED";
        public const string TestSuiteDirectoryNotFound = "TEST_SUITE_DIRECTORY_NOT_FOUND";
        public const string TestSuiteEmpty = "TEST_SUITE_EMPTY";
        public const string YamlFieldTypeInvalid = "YAML_FIELD_TYPE_INVALID";
        public const string YamlParseError = "YAML_PARSE_ERROR";
    }

    /// <summary>
    /// Exception raised by UPilot Flow operations.
    /// </summary>
    public sealed class UPilotFlowException : Exception
    {
        public UPilotFlowException(string errorCode, string message)
            : base(message)
        {
            ErrorCode = errorCode;
        }

        public UPilotFlowException(string errorCode, string message, Exception innerException)
            : base(message, innerException)
        {
            ErrorCode = errorCode;
        }

        /// <summary>
        /// Stable machine-readable error code.
        /// </summary>
        public string ErrorCode { get; }
    }

    /// <summary>
    /// Parsed YAML test case definition.
    /// </summary>
    [Serializable]
    public sealed class TestCaseDefinition
    {
        public int SchemaVersion = UPilotFlowSchema.CurrentVersion;
        public string Name;
        public string Subtitle = string.Empty;
        public string Description = string.Empty;
        public int? FinallyTimeoutMs;
        public int? CaseTimeoutMs;
        public string ExpectedResult;
        public List<string> ExpectedErrorCodes = new List<string>();
        public FixtureDefinition Fixture = new FixtureDefinition();
        public DataSourceDefinition Data = new DataSourceDefinition();
        public List<StepDefinition> Steps = new List<StepDefinition>();
        public string SourceFile;
        public List<string> Tags = new List<string>();
    }

    /// <summary>
    /// Setup and teardown groups for a case.
    /// </summary>
    [Serializable]
    public sealed class FixtureDefinition
    {
        public List<StepDefinition> Setup = new List<StepDefinition>();
        public List<StepDefinition> Teardown = new List<StepDefinition>();
        public HostWindowDefinition HostWindow;
    }

    /// <summary>
    /// Host window declaration used when YAML runs without a root override.
    /// </summary>
    [Serializable]
    public sealed class HostWindowDefinition
    {
        public string Type;
        public bool ReopenIfOpen = true;

        public HostWindowDefinition Clone()
        {
            return new HostWindowDefinition
            {
                Type = Type,
                ReopenIfOpen = ReopenIfOpen,
            };
        }
    }

    /// <summary>
    /// Data source declaration.
    /// </summary>
    [Serializable]
    public sealed class DataSourceDefinition
    {
        public List<Dictionary<string, string>> Rows = new List<Dictionary<string, string>>();
        public string FromCsv;
        public string FromJson;
        public bool HasInlineRows => Rows != null && Rows.Count > 0;
    }

    /// <summary>
    /// Parsed YAML step definition.
    /// </summary>
    [Serializable]
    public sealed class StepDefinition
    {
        public string Name;
        public string Action;
        public string FastCaptureTarget;
        public string Selector;
        public string Value;
        public string Expected;
        public string Timeout;
        public string Duration;
        public ConditionDefinition If;
        public LoopDefinition RepeatWhile;
        public Dictionary<string, string> Parameters = new Dictionary<string, string>(StringComparer.Ordinal);

        public StepDefinition Clone()
        {
            return new StepDefinition
            {
                Name = Name,
                Action = Action,
                FastCaptureTarget = FastCaptureTarget,
                Selector = Selector,
                Value = Value,
                Expected = Expected,
                Timeout = Timeout,
                Duration = Duration,
                If = If?.Clone(),
                RepeatWhile = RepeatWhile?.Clone(),
                Parameters = new Dictionary<string, string>(Parameters, StringComparer.Ordinal),
            };
        }
    }

    /// <summary>
    /// Conditional execution metadata.
    /// </summary>
    [Serializable]
    public sealed class ConditionDefinition
    {
        public string Exists;
        public string NotExists;

        public ConditionDefinition Clone()
        {
            return new ConditionDefinition
            {
                Exists = Exists,
                NotExists = NotExists,
            };
        }
    }

    /// <summary>
    /// Loop definition metadata.
    /// </summary>
    [Serializable]
    public sealed class LoopDefinition
    {
        public ConditionDefinition Condition = new ConditionDefinition();
        public List<StepDefinition> Steps = new List<StepDefinition>();
        public int MaxIterations = 1000;

        public LoopDefinition Clone()
        {
            var clone = new LoopDefinition
            {
                Condition = Condition?.Clone(),
                MaxIterations = MaxIterations,
            };

            foreach (StepDefinition step in Steps)
            {
                clone.Steps.Add(step.Clone());
            }

            return clone;
        }
    }

    /// <summary>
    /// Compile-time diagnostic.
    /// </summary>
    [Serializable]
    public sealed class CompileDiagnostic
    {
        public string Kind;
        public string Code;
        public string Message;
        public int? Line;
        public int? Column;
        public string Suggestion;
    }

}
