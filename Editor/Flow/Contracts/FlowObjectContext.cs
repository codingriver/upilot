using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Opt-in object callbacks on the existing phased executor. Legacy IFlowStep remains supported.</summary>
    public interface IFlowObjectStep : IFlowPhasedStep
    {
        string Validate(FlowStepContext context);
        void Execute(FlowStepContext context);
        string Poll(FlowStepContext context);
        string GetError(FlowStepContext context, string errorCode);
        void Cancel(FlowStepContext context);
        string Cleanup(FlowStepContext context);
        string Restore(FlowStepContext context);
    }

    /// <summary>Case business state. Writes join the current authorized callback draft, never mutate persisted snapshots.</summary>
    public sealed class FlowCaseState
    {
        private readonly Func<FlowJsonValue> _read;
        private readonly Action<string, FlowJsonValue> _write;
        internal FlowCaseState(Func<FlowJsonValue> read, Action<string, FlowJsonValue> write)
        { _read = read; _write = write; }
        public FlowJsonValue Snapshot => _read();
        public FlowJsonValue Get(string key) => _read().Property(key);
        public bool Contains(string key) => Get(key) != null;
        public void Set(string key, FlowJsonValue value) => _write(key, value ?? throw new ArgumentNullException(nameof(value)));
        public void Set(string key, string value) => Set(key, FlowJsonValue.From(value));
        public void Set(string key, bool value) => Set(key, FlowJsonValue.From(value));
        public void Set(string key, long value) => Set(key, FlowJsonValue.From(value));
        public void Set(string key, double value) => Set(key, FlowJsonValue.From(value));
        public void Remove(string key) => _write(key, null);
    }

    /// <summary>One Case activation, isolated from other selections and runs. Definitions and inputs are immutable.</summary>
    public sealed class FlowCaseContext
    {
        private readonly Dictionary<string, FlowStepContext> _steps = new(StringComparer.Ordinal);
        public string RunId { get; }
        public string SelectionId { get; }
        public string ActivationId { get; }
        public FlowCase Definition { get; }
        public FlowJsonValue Inputs { get; }
        public FlowCaseState State { get; }
        /// <summary>Indexed by the actual occurrence ID, including loop iteration identity.</summary>
        public IReadOnlyDictionary<string, FlowStepContext> Steps { get; }
        internal FlowCaseContext(string runId, string selectionId, string activationId, FlowCase definition,
            FlowJsonValue inputs, FlowCaseState state)
        {
            RunId = runId; SelectionId = selectionId; ActivationId = activationId;
            Definition = definition; Inputs = inputs; State = state;
            Steps = new ReadOnlyDictionary<string, FlowStepContext>(_steps);
        }
        internal void Add(FlowStepContext step) => _steps.Add(step.InstanceId, step);
    }

    /// <summary>Arguments are prepared once per occurrence. Dynamic reads and writes retain the original owner guards.</summary>
    public sealed class FlowStepContext
    {
        private readonly Func<FlowJsonValue> _checkpoint, _outputs;
        private readonly Action<FlowJsonValue> _save;
        private readonly Action<string, FlowJsonValue> _publish;
        public FlowCaseContext Case { get; }
        public string RunId => Case.RunId;
        public string InstanceId { get; }
        public string NodeId { get; }
        public FlowJsonValue Arguments { get; }
        public FlowJsonValue Inputs => Arguments;
        public FlowJsonValue Checkpoint => _checkpoint();
        /// <summary>Only accepted output after successful execution and verified cleanup.</summary>
        public FlowJsonValue Outputs => _outputs();
        internal FlowStepContext(FlowCaseContext owner, string instanceId, string nodeId, FlowJsonValue arguments,
            Func<FlowJsonValue> checkpoint, Func<FlowJsonValue> outputs, Action<FlowJsonValue> save,
            Action<string, FlowJsonValue> publish)
        {
            Case = owner; InstanceId = instanceId; NodeId = nodeId; Arguments = arguments;
            _checkpoint = checkpoint; _outputs = outputs; _save = save; _publish = publish;
        }
        public void SaveCheckpoint(FlowJsonValue checkpoint) => _save(checkpoint ?? throw new ArgumentNullException(nameof(checkpoint)));
        public void PublishOutput(string key, FlowJsonValue value) => _publish(key, value ?? throw new ArgumentNullException(nameof(value)));
        public void PublishOutput(string key, string value) => PublishOutput(key, FlowJsonValue.From(value));
        public void PublishOutput(string key, bool value) => PublishOutput(key, FlowJsonValue.From(value));
        public void PublishOutput(string key, long value) => PublishOutput(key, FlowJsonValue.From(value));
        public void PublishOutput(string key, double value) => PublishOutput(key, FlowJsonValue.From(value));
    }
}
