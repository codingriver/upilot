using System;
using UnityEngine;

namespace CodingRiver.UPilot.Flow.Editor
{
    /// <summary>Observed release of one execution's input fixture, never service state.</summary>
    public enum FlowInputReleaseState
    {
        NotAcquired,
        Pending,
        Released,
        Failed,
        Unverified,
    }

    /// <summary>A driver owns its fixture and devices. No optional SDK types cross this port.</summary>
    public interface IFlowInputDriver : IDisposable
    {
        string DriverName { get; }
        bool IsReady { get; }
        FlowInputReleaseState ReleaseState { get; }
        bool SupportsKey(KeyCode key);
        void EnsureReady();
        bool TryPressKey(KeyCode key);
        void SendText(string text);
    }

    /// <summary>Unity-facing input session used by Flow actions and compatibility wrappers.</summary>
    public sealed class FlowInputSession : IDisposable
    {
        private readonly IFlowInputDriver _driver;

        public FlowInputSession(IFlowInputDriver driver)
        {
            _driver = driver ?? throw new ArgumentNullException(nameof(driver));
        }

        public string DriverName => _driver.DriverName;
        public bool IsReady => _driver.IsReady;
        public FlowInputReleaseState ReleaseState => _driver.ReleaseState;
        public bool SupportsKey(KeyCode key) => _driver.SupportsKey(key);
        public void EnsureReady() => _driver.EnsureReady();
        public bool TryPressKey(KeyCode key) => _driver.TryPressKey(key);
        public void SendText(string text) => _driver.SendText(text);
        public void Dispose() => _driver.Dispose();
    }
}
