using System;
using System.Runtime.ExceptionServices;
using CodingRiver.UPilot.Flow.Editor;
using UnityEngine;
using UnityEngine.InputSystem;

[assembly: System.Runtime.CompilerServices.InternalsVisibleTo("UPilot.Flow.InputSystem.TestFramework.Editor.Tests")]

namespace CodingRiver.UPilot.Flow.Providers.InputSystem
{
    /// <summary>Owns a single native fixture. Failed setup or input is never retried.</summary>
    public sealed class InputSystemFlowInputDriver : IFlowInputDriver
    {
        private readonly IInputSystemBackend _backend;
        private ExceptionDispatchInfo _failure;
        private bool _ownsFixture;
        private bool _ready;
        private bool _disposed;

        public InputSystemFlowInputDriver() : this(new NativeInputSystemBackend()) { }

        internal InputSystemFlowInputDriver(IInputSystemBackend backend)
        {
            _backend = backend ?? throw new ArgumentNullException(nameof(backend));
        }

        public string DriverName => "InputSystemTestFramework";
        public bool IsReady => _ready && !_disposed && _failure == null;
        public FlowInputReleaseState ReleaseState { get; private set; }

        // SDK-specific compatibility lives in the SDK provider, never Flow.Editor.
        public Keyboard Keyboard => _backend.Keyboard;
        public Mouse Mouse => _backend.Mouse;

        public bool SupportsKey(KeyCode key) => InputSystemKeyMapping.TryMap(key, out _);

        public void EnsureReady()
        {
            ThrowIfUnavailable();
            if (_ready) return;

            string operation = "set up the input fixture";
            try
            {
                ReleaseState = FlowInputReleaseState.Unverified;
                _backend.SetUpFixture();
                _ownsFixture = true;
                ReleaseState = FlowInputReleaseState.Pending;
                operation = "create the input devices";
                _backend.CreateDevices();
                _ready = true;
            }
            catch (Exception failure)
            {
                RecordFailure(operation, failure);
                // Only a returned setup call proves that this driver owns a fixture to release.
                // A throwing setup has unknown side effects and must not be replayed or popped blindly.
                ReleaseOwnedFixturePreserving();
                throw;
            }
        }

        public bool TryPressKey(KeyCode key)
        {
            ThrowIfUnavailable();
            if (!InputSystemKeyMapping.TryMap(key, out Key mapped)) return false;
            PressKey(mapped);
            return true;
        }

        public void PressKey(Key key)
        {
            EnsureReady();
            try
            {
                _backend.PressKey(key);
            }
            catch (Exception failure)
            {
                RecordFailure("dispatch a key", failure);
                throw;
            }
        }

        public void SendText(string text)
        {
            ThrowIfUnavailable();
            if (string.IsNullOrEmpty(text)) return;
            EnsureReady();
            try
            {
                _backend.SendText(text);
            }
            catch (Exception failure)
            {
                RecordFailure("dispatch text", failure);
                throw;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseOwnedFixture();
        }

        private void ThrowIfUnavailable()
        {
            if (_disposed) throw new ObjectDisposedException(nameof(InputSystemFlowInputDriver));
            _failure?.Throw();
        }

        private void RecordFailure(string operation, Exception failure)
        {
            _ready = false;
            _failure = ExceptionDispatchInfo.Capture(failure);
            FlowStepDiagnostics.Capture().Rethrowing(failure, "Flow InputSystem failed to " + operation + ".");
        }

        private void ReleaseOwnedFixturePreserving()
        {
            try
            {
                ReleaseOwnedFixture(secondaryFailure: true);
            }
            catch (Exception)
            {
                // The original initialization exception remains the propagated failure.
                // ReleaseOwnedFixture already logged the cleanup failure and retained Failed evidence.
            }
        }

        private void ReleaseOwnedFixture(bool secondaryFailure = false)
        {
            if (!_ownsFixture) return;
            _ownsFixture = false;
            _ready = false;
            try
            {
                _backend.TearDownFixture();
                ReleaseState = FlowInputReleaseState.Released;
            }
            catch (Exception failure)
            {
                ReleaseState = FlowInputReleaseState.Failed;
                var diagnostics = FlowStepDiagnostics.Capture();
                const string message = "Flow InputSystem failed to release the input fixture.";
                if (secondaryFailure) diagnostics.Exception(failure, message);
                else diagnostics.Rethrowing(failure, message);
                throw;
            }
        }
    }
}
