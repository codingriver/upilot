using System;

namespace CodingRiver.UPilot.Flow
{
    [Serializable]
    public sealed class FlowFocusBudgetState
    {
        public string targetKey;
        public bool initialAttempted;
        public int recoveryAttempts;
    }

    /// <summary>Execution-local focus budget, resolved from the current Case draft on every use.
    /// No timer, scheduler, input replay or service lifecycle state.</summary>
    public sealed class FlowFocusBudget
    {
        public const int DefaultRecoveryLimit = 3;
        [ThreadStatic] private static Scope _current;
        private readonly FlowFocusBudgetState _local = new();
        private readonly string _targetKey;
        private readonly int _limit;
        public int RecoveryAttempts { get; private set; }
        public FlowFocusBudget(string targetKey, int recoveryLimit = DefaultRecoveryLimit)
        {
            if (string.IsNullOrWhiteSpace(targetKey)) throw new ArgumentException("FLOW_FOCUS_EXACT_TARGET_REQUIRED");
            if (recoveryLimit < 1 || recoveryLimit > DefaultRecoveryLimit) throw new ArgumentOutOfRangeException(nameof(recoveryLimit));
            _targetKey = targetKey; _limit = recoveryLimit; _local.targetKey = targetKey;
        }
        private FlowFocusBudgetState State()
        {
            var state = _current == null ? _local : _current.Resolve(_targetKey);
            if (state == null || state.targetKey != _targetKey || state.recoveryAttempts < 0
                || state.recoveryAttempts > DefaultRecoveryLimit)
                throw new InvalidOperationException("FLOW_FOCUS_BUDGET_INVALID");
            RecoveryAttempts = state.recoveryAttempts; return state;
        }
        public void ObserveFocused() { State().initialAttempted = true; }
        public void BeforeAcquire(string errorCode = "FLOW_FOCUS_RETRY_LIMIT_EXCEEDED")
        {
            var state = State();
            if (state.initialAttempted)
            {
                if (state.recoveryAttempts >= _limit) throw new InvalidOperationException(errorCode);
                state.recoveryAttempts++; RecoveryAttempts = state.recoveryAttempts;
            }
            state.initialAttempted = true;
        }
        // Installed only by the existing executor around a callback. Read-only callbacks
        // get a rejecting resolver; a retained helper can never mutate an earlier draft.
        public static IDisposable EnterCallback(Func<string, FlowFocusBudgetState> resolve)
        {
            if (resolve == null) throw new ArgumentNullException(nameof(resolve));
            var scope = new Scope(resolve, _current); _current = scope; return scope;
        }
        private sealed class Scope : IDisposable
        {
            internal readonly Func<string, FlowFocusBudgetState> Resolve;
            private readonly Scope _previous;
            internal Scope(Func<string, FlowFocusBudgetState> resolve, Scope previous) { Resolve = resolve; _previous = previous; }
            public void Dispose()
            {
                if (!ReferenceEquals(_current, this)) throw new InvalidOperationException("FLOW_FOCUS_SCOPE_MISMATCH");
                _current = _previous;
            }
        }
    }
}
