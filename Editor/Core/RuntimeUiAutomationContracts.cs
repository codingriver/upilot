using System;
using UnityEngine;

namespace CodingRiver.UPilot
{
    /// <summary>Identity-bound UI object. A detached/replaced control never becomes a new target.</summary>
    public sealed class RuntimeUiBinding
    {
        public GameObject Owner { get; }
        public string Backend { get; }
        public object Control { get; }
        internal string Domain { get; }
        public RuntimeUiClickEvidence ClickEvidence { get; internal set; }
        internal object NativeHost, NativePanel;
        public RuntimeUiBinding(GameObject owner, string backend, object control)
        { Owner = owner; Backend = backend; Control = control; Domain = RuntimeUiAutomationService.Domain; }
    }

    [Serializable]
    public sealed class RuntimeUiObservation
    {
        public bool exists, enabled, visible, interactable, focused, hasValue, hasText;
        public string text = "", value = "", valueType = "string";
        // Live adapter hints only. A serialized baseline cannot authorize or defer dispatch.
        public bool InputPending { get; set; }
        public bool CanvasFramePending { get; set; }
        public string InteractionReason { get; set; }
        public RuntimeUiHitSample Geometry { get; set; }
    }

    [Serializable]
    public sealed class RuntimeUiActionReceipt
    {
        public bool dispatched;
        // Event delivery never proves a project's business effect.
        public bool businessEffectVerified;
        public string backend, action;
    }

    public sealed class RuntimeUiAutomationException : InvalidOperationException
    {
        public string Code { get; }
        public RuntimeUiClickEvidence ClickEvidence { get; internal set; }
        public RuntimeUiAutomationException(string code, string message) : base(message) { Code = code; }
    }

    /// <summary>Optional assemblies register a typed adapter; core never loads optional packages by reflection.</summary>
    public interface IRuntimeUiAutomationAdapter
    {
        string Backend { get; }
        RuntimeUiBinding Bind(GameObject owner, string elementName);
        RuntimeUiObservation Observe(RuntimeUiBinding binding);
        RuntimeUiActionReceipt Click(RuntimeUiBinding binding);
        RuntimeUiActionReceipt Input(RuntimeUiBinding binding, string text, string mode);
    }

    /// <summary>Opt-in notifying assignment. Event-only adapters need not implement it.</summary>
    public interface IRuntimeUiTextSetter
    {
        void SetText(RuntimeUiBinding binding, string value);
    }

    public interface IRuntimeUiInputAdapter
    {
        void PrepareInput(RuntimeUiBinding binding);
        bool IsInputFocused(RuntimeUiBinding binding);
    }

    /// <summary>Exact native text edges used by an original Flow input sequence.</summary>
    public interface IRuntimeUiInputEventAdapter : IRuntimeUiInputAdapter
    {
        bool UsesKeyUpEvents { get; }
        void DispatchInputEvent(RuntimeUiBinding binding, Event input);
        void RestoreInputSelection(RuntimeUiBinding binding, int cursor, int anchor);
    }

    [Serializable]
    public sealed class RuntimeUiInputJob
    {
        public string jobId { get; internal set; }
        public string runId { get; internal set; }
        public string instanceId { get; internal set; }
        public string status { get; internal set; } = "pending";
        public string errorCode { get; internal set; }
        public string errorMessage { get; internal set; }
        public long deadlineUtcMs { get; internal set; }
        public RuntimeUiActionReceipt receipt { get; internal set; }
        // These strings describe the editing buffer; observation.value remains the committed native value.
        public string beforeValue { get; internal set; }
        public string expectedValue { get; internal set; }
        public string observedValue { get; internal set; }
        public bool valueVerified { get; internal set; }
        public RuntimeUiObservation beforeObservation { get; internal set; }
        public RuntimeUiObservation observation { get; internal set; }
        internal RuntimeUiBinding binding;
        internal string text, mode;
        internal long acceptedTick;
        internal bool dispatchStarted;
        internal bool executorOwned;
        [NonSerialized] internal Exception failure;
        [NonSerialized] internal Flow.FlowStepDiagnostics diagnostics;
        public bool Terminal => status != "pending" && status != "dispatching";
    }
}
