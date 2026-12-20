using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [FilePath("ProjectSettings/UPilotFlowSettings.asset", FilePathAttribute.Location.ProjectFolder)]
    public sealed partial class UPilotFlowProjectSettings : ScriptableSingleton<UPilotFlowProjectSettings>
    {
        public const string SettingsPath = "Project/UPilot Flow";
        [SerializeField] private bool _hideOperationTarget;
        // Zero in an older serialized asset means the feature's default; an explicit zero-frame hold is valid.
        [SerializeField] private int _targetHoldPlusOne;
        internal bool ShowOperationTarget { get => !_hideOperationTarget; set => _hideOperationTarget = !value; }
        internal int TargetHoldMs
        {
            get => _targetHoldPlusOne <= 0 ? 300 : Mathf.Clamp(_targetHoldPlusOne - 1, 0, 5000);
            set => _targetHoldPlusOne = Mathf.Clamp(value, 0, 5000) + 1;
        }
        [InitializeOnLoadMethod]
        private static void BindTargetHighlightSettings()
        {
            Highlighting.TargetHighlighter.ReadEnabled = () => instance.ShowOperationTarget;
            Highlighting.TargetHighlighter.ReadDuration = () => instance.TargetHoldMs;
        }
        public const int MaxPreStepDelayMs = 60000;
        [SerializeField] private int _defaultStringLength = FlowFieldLimits.DefaultString;
        [SerializeField] private int _defaultArrayItems = FlowFieldLimits.DefaultItems;
        public int DefaultStringLength { get => _defaultStringLength > 0 ? _defaultStringLength : FlowFieldLimits.DefaultString; set => _defaultStringLength = Positive(value); }
        public int DefaultArrayItems { get => _defaultArrayItems > 0 ? _defaultArrayItems : FlowFieldLimits.DefaultItems; set => _defaultArrayItems = Positive(value); }
        [SerializeField] private int _inputJsonMaxLength = FlowInputJsonLimits.DefaultLength;
        [SerializeField] private int _inputJsonMaxDepth = FlowInputJsonLimits.DefaultDepth;
        public int InputJsonMaxLength
        {
            get => _inputJsonMaxLength >= 2 ? _inputJsonMaxLength : FlowInputJsonLimits.DefaultLength;
            set => _inputJsonMaxLength = value >= 2 ? value : throw new System.ArgumentOutOfRangeException(nameof(value));
        }
        public int InputJsonMaxDepth { get => _inputJsonMaxDepth > 0 ? _inputJsonMaxDepth : FlowInputJsonLimits.DefaultDepth; set => _inputJsonMaxDepth = Positive(value); }
        [InitializeOnLoadMethod] private static void LoadFieldLimits() => instance.ApplyFieldLimits();
        internal void ApplyFieldLimits()
        {
            FlowFieldLimits.SetProject(DefaultStringLength, DefaultArrayItems);
            FlowInputJsonLimits.SetProject(InputJsonMaxLength, InputJsonMaxDepth);
        }
        internal static System.Func<FlowDiagnosticLevel> ReadProjectLogLevel;
        public FlowDiagnosticLevel LogLevel
        {
            get => ReadProjectLogLevel?.Invoke() ?? FlowDiagnosticLevel.Info;
            [System.Obsolete("Set the project log level in UPilot maintenance settings.")] set { }
        }
        [SerializeField] private int _preStepDelayMs;
        [SerializeField] private int _finallyTimeoutMs = (int)FlowCase.DefaultFinallyTimeoutMs;
        public int FinallyTimeoutMs
        {
            get => _finallyTimeoutMs;
            set { if (value <= 0) throw new System.ArgumentOutOfRangeException(nameof(value)); _finallyTimeoutMs = value; }
        }
        [SerializeField] private int _stepTimeoutMs = FlowTimeoutDefaults.DefaultStepMs;
        [SerializeField] private int _cleanupTimeoutMs = FlowTimeoutDefaults.DefaultCleanupMs;
        [SerializeField] private bool _automaticCaseTimeout = true;
        [SerializeField] private int _caseTimeoutMs = 300000;
        [SerializeField] private int _modeTimeoutMs = FlowTimeoutDefaults.DefaultModeMs;
        [SerializeField] private int _reportTimeoutMs = FlowTimeoutDefaults.DefaultReportMs;
        [SerializeField] private int _fixtureAcquireMs = 30000, _fixtureReleaseMs = 30000;
        public int FixtureAcquireMs { get => _fixtureAcquireMs; set => _fixtureAcquireMs = Positive(value); }
        public int FixtureReleaseMs { get => _fixtureReleaseMs; set => _fixtureReleaseMs = Positive(value); }
        [SerializeField] private int _failurePauseTimeoutMs = 30000;
        [SerializeField] private bool _failurePauseManual;
        private static int Positive(int value) => value > 0 ? value : throw new System.ArgumentOutOfRangeException(nameof(value));
        public int StepTimeoutMs { get => _stepTimeoutMs; set => _stepTimeoutMs = Positive(value); }
        public int CleanupTimeoutMs { get => _cleanupTimeoutMs; set => _cleanupTimeoutMs = Positive(value); }
        public bool AutomaticCaseTimeout { get => _automaticCaseTimeout; set => _automaticCaseTimeout = value; }
        public int CaseTimeoutMs { get => _caseTimeoutMs; set => _caseTimeoutMs = Positive(value); }
        public int ModeTimeoutMs { get => _modeTimeoutMs; set => _modeTimeoutMs = Positive(value); }
        public int ReportTimeoutMs { get => _reportTimeoutMs; set => _reportTimeoutMs = Positive(value); }
        public int FailurePauseTimeoutMs { get => _failurePauseTimeoutMs; set => _failurePauseTimeoutMs = Positive(value); }
        public bool FailurePauseManual { get => _failurePauseManual; set => _failurePauseManual = value; }
        public FlowTimeoutDefaults CaptureTimeoutDefaults() => new(StepTimeoutMs, CleanupTimeoutMs,
            AutomaticCaseTimeout ? 0 : CaseTimeoutMs, FinallyTimeoutMs, ModeTimeoutMs, ReportTimeoutMs, FixtureAcquireMs, FixtureReleaseMs, RuntimeTimeouts, CaptureStepTimeoutOverrides());
        public void ResetDefaults()
        {
            DefaultStringLength = FlowFieldLimits.DefaultString; DefaultArrayItems = FlowFieldLimits.DefaultItems;
            InputJsonMaxLength = FlowInputJsonLimits.DefaultLength; InputJsonMaxDepth = FlowInputJsonLimits.DefaultDepth;
            _runtimeTimeouts = new FlowRuntimeTimeouts(); _specialStepTimeouts.Clear();
            _stepTimeoutMs = FlowTimeoutDefaults.DefaultStepMs; _cleanupTimeoutMs = FlowTimeoutDefaults.DefaultCleanupMs;
            _automaticCaseTimeout = true; _caseTimeoutMs = 300000; _finallyTimeoutMs = 120000;
            _modeTimeoutMs = FlowTimeoutDefaults.DefaultModeMs; _reportTimeoutMs = FlowTimeoutDefaults.DefaultReportMs;
            _runnerBatchTimeoutMinutes = 120; RunnerPreparationTimeoutSeconds = 60;
            _fixtureAcquireMs = _fixtureReleaseMs = 30000;
            _failurePauseTimeoutMs = 30000; _failurePauseManual = false;
            _caseRootDirectory = "Assets"; _filePreparation = _csharpPreparation = FlowPreparationTiming.BeforeCase;
            _preparationSettingsVersion = 1; _runnerContinueOnCaseFailure = true; _runnerGenerateJUnit = _runnerGenerateMarkdown = _performanceDetails = false;
            _runnerContinueOnStepFailure = _runnerDebugOnFailure = false; _preStepDelayMs = 0;
            _hideCurrentStepInView = false;
            ShowOperationTarget = true;
            TargetHoldMs = 300;
            _requireOfficialHostByDefault = _requireOfficialPointerDriverByDefault = _requireInputSystemKeyboardDriverByDefault = false;
        }
        [SerializeField] private string _caseRootDirectory = "Assets";
        [SerializeField] private bool _requireOfficialHostByDefault;
        [SerializeField] private bool _requireOfficialPointerDriverByDefault;
        [SerializeField] private bool _requireInputSystemKeyboardDriverByDefault;
        [SerializeField] private bool _runnerContinueOnCaseFailure = true;
        [SerializeField] private bool _runnerContinueOnStepFailure;
        [SerializeField] private bool _runnerDebugOnFailure = false;
        [SerializeField] private bool _runnerGenerateJUnit;
        [SerializeField] private bool _runnerGenerateMarkdown;
        public bool RunnerGenerateMarkdown { get => _runnerGenerateMarkdown; set => _runnerGenerateMarkdown = value; }
        [SerializeField] private bool _performanceDetails;
        public bool PerformanceDetails { get => _performanceDetails; set => _performanceDetails = value; }
        // A missing field in an existing project keeps the overlay enabled.
        [SerializeField] private bool _hideCurrentStepInView;
        internal bool ShowCurrentStepInView { get => !_hideCurrentStepInView; set => _hideCurrentStepInView = !value; }
        internal static event System.Action<bool> CurrentStepViewSettingSaved;
        public bool RunnerGenerateJUnit { get => _runnerGenerateJUnit; set => _runnerGenerateJUnit = value; }
        [SerializeField] private int _preparationSettingsVersion;
        [SerializeField] private FlowPreparationTiming _filePreparation;
        [SerializeField] private FlowPreparationTiming _csharpPreparation;
        [SerializeField] private int _runnerBatchTimeoutMinutes = 120;
        [SerializeField] private int _runnerPreparationTimeoutSeconds = 60;

        private void EnsurePreparationSettings()
        {
            if (_preparationSettingsVersion != 0) return;
            // Missing fields in an existing asset preserve the old eager behavior. New projects opt in.
            var initial = System.IO.File.Exists("ProjectSettings/UPilotFlowSettings.asset")
                ? FlowPreparationTiming.BeforeRun : FlowPreparationTiming.BeforeCase;
            _filePreparation = _csharpPreparation = initial;
            _preparationSettingsVersion = 1;
        }
        public FlowPreparationTiming FilePreparation
        {
            get { EnsurePreparationSettings(); return _filePreparation; }
            set { EnsurePreparationSettings(); _filePreparation = value; }
        }
        public FlowPreparationTiming CSharpPreparation
        {
            get { EnsurePreparationSettings(); return _csharpPreparation; }
            set { EnsurePreparationSettings(); _csharpPreparation = value; }
        }
        public int RunnerBatchTimeoutMinutes
        { get => Mathf.Clamp(_runnerBatchTimeoutMinutes, 1, 1440); set => _runnerBatchTimeoutMinutes = Mathf.Clamp(value, 1, 1440); }
        private static int s_preparationTimeoutMs = 60000;
        public static int PreparationTimeoutSnapshotMs => System.Threading.Volatile.Read(ref s_preparationTimeoutMs);
        public int RunnerPreparationTimeoutSeconds
        {
            get { int value = Mathf.Clamp(_runnerPreparationTimeoutSeconds, 1, 600); System.Threading.Volatile.Write(ref s_preparationTimeoutMs, value * 1000); return value; }
            set { _runnerPreparationTimeoutSeconds = Mathf.Clamp(value, 1, 600); System.Threading.Volatile.Write(ref s_preparationTimeoutMs, _runnerPreparationTimeoutSeconds * 1000); }
        }

        public bool RunnerContinueOnCaseFailure
        {
            get => _runnerContinueOnCaseFailure;
            set => _runnerContinueOnCaseFailure = value;
        }

        public bool RunnerContinueOnStepFailure
        {
            get => _runnerContinueOnStepFailure;
            set => _runnerContinueOnStepFailure = value;
        }

        public bool RunnerDebugOnFailure
        {
            get => _runnerDebugOnFailure;
            set => _runnerDebugOnFailure = value;
        }

        public bool AlwaysEnableVerboseLog
        {
            get => LogLevel == FlowDiagnosticLevel.Debug;
            [System.Obsolete("Set the project log level in UPilot maintenance settings.")] set { }
        }

        public string CaseRootDirectory
        {
            get => string.IsNullOrWhiteSpace(_caseRootDirectory) ? "Assets" : _caseRootDirectory;
            set => _caseRootDirectory = string.IsNullOrWhiteSpace(value) ? "Assets" : value.Trim().Replace('\\', '/').TrimEnd('/');
        }

        public int PreStepDelayMs
        {
            get => Mathf.Clamp(_preStepDelayMs, 0, 60000);
            set => _preStepDelayMs = Mathf.Clamp(value, 0, 60000);
        }

        public bool RequireOfficialHostByDefault
        {
            get => _requireOfficialHostByDefault;
            set => _requireOfficialHostByDefault = value;
        }

        public bool RequireOfficialPointerDriverByDefault
        {
            get => _requireOfficialPointerDriverByDefault;
            set => _requireOfficialPointerDriverByDefault = value;
        }

        public bool RequireInputSystemKeyboardDriverByDefault
        {
            get => _requireInputSystemKeyboardDriverByDefault;
            set => _requireInputSystemKeyboardDriverByDefault = value;
        }

        public void SaveSettings()
        {
            EnsurePreparationSettings();
            Save(true);
            ApplyFieldLimits();
            if (!ShowOperationTarget) Highlighting.TargetHighlighter.CancelAll();
            CurrentStepViewSettingSaved?.Invoke(ShowCurrentStepInView);
        }
    }

}
