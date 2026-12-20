// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Threading;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>One synchronous ownership scope. It does not schedule callbacks or survive a Domain Reload.</summary>
    public sealed class FlowFixtureScope : IDisposable
    {
        private sealed class Entry { internal string Name; internal Action Release; internal Func<bool> Verify; }
        private readonly List<Entry> _entries = new List<Entry>();
        private readonly List<string> _unresolved = new List<string>();
        private readonly int _thread = Thread.CurrentThread.ManagedThreadId;
        private readonly string _run, _operation, _instance, _occurrence;
        private readonly long _businessDeadline;
        private bool _closed, _releasing;
        private AggregateException _error;
        private FlowFixtureScope(FlowCommittedPhase owner)
        {
            // Do not retain the committed callback or the executor snapshot captured by its delegates.
            _run = owner?.RunId; _operation = owner?.OperationId; _instance = owner?.InstanceId; _occurrence = owner?.OccurrenceId;
            _businessDeadline = owner?.DeadlineUtcMs ?? long.MaxValue; Unresolved = _unresolved.AsReadOnly();
        }
        /// <summary>Names of failed or unattempted releases, in cleanup order. Successful releases are not retried.</summary>
        public IReadOnlyList<string> Unresolved { get; }
        /// <summary>Use in one synchronous Editor operation. The caller owns its lexical lifetime.</summary>
        public static FlowFixtureScope OpenLocal() => new FlowFixtureScope(null);
        /// <summary>Run one synchronous fixture body, preserving both the business and the cleanup exception.</summary>
        public static T UseLocal<T>(Func<FlowFixtureScope, T> body)
        {
            if (body == null) throw new ArgumentNullException(nameof(body));
            var scope = OpenLocal(); T value;
            try { value = body(scope); }
            catch (Exception business)
            {
                try { scope.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException("Fixture body and cleanup both failed.", business, cleanup); }
                throw;
            }
            scope.Dispose(); return value;
        }
        /// <summary>Open from the actual committed Begin/Observe, not Validate or Poll. Set OwnsTransientResource on the Step.</summary>
        public static FlowFixtureScope ForStep(FlowCommittedPhase phase)
        {
            if (phase == null || phase.Purpose != FlowPhasePurpose.Business || string.IsNullOrEmpty(phase.RunId) || string.IsNullOrEmpty(phase.InstanceId))
                throw new InvalidOperationException("A committed business occurrence is required.");
            if (Expired(phase.DeadlineUtcMs)) throw new TimeoutException("The original business deadline has elapsed.");
            return new FlowFixtureScope(phase);
        }
        internal void BeforeAcquire()
        {
            CheckThread();
            if (_closed || _releasing) throw new InvalidOperationException("Fixture is closed or releasing.");
            if (_run != null && Expired(_businessDeadline)) throw new TimeoutException("The original business deadline has elapsed.");
            if (_entries.Count >= 256) throw new InvalidOperationException("A fixture may own at most 256 releases.");
        }
        private void CheckThread()
        { if (Thread.CurrentThread.ManagedThreadId != _thread) throw new InvalidOperationException("Fixture belongs to another thread."); }
        private static bool Expired(long deadline) => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= deadline;
        /// <summary>Register bounded synchronous cleanup and a separate readback, in dependency/acquisition order.</summary>
        public void Defer(string name, Action release, Func<bool> isReleased)
        {
            BeforeAcquire();
            if (string.IsNullOrWhiteSpace(name) || name.Length > 256) throw new ArgumentException("A short resource label is required.", nameof(name));
            if (release == null || isReleased == null) throw new ArgumentNullException(release == null ? nameof(release) : nameof(isReleased));
            _entries.Add(new Entry { Name = name, Release = release, Verify = isReleased });
        }
        /// <summary>Dispose only a caller-owned subscription/resource. Returning from Dispose alone is not proof.</summary>
        public void TrackDisposable(string name, IDisposable owned, Func<bool> isReleased)
        { if (owned == null) throw new ArgumentNullException(nameof(owned)); Defer(name, owned.Dispose, isReleased); }
        /// <summary>Release the original Step occurrence in its committed cleanup phase and unextended deadline.</summary>
        public void ReleaseAndVerify(FlowCommittedPhase phase)
        {
            if (_run == null || phase == null || phase.Purpose != FlowPhasePurpose.Cleanup || phase.RunId != _run
                || phase.InstanceId != _instance || phase.OperationId != _operation || phase.OccurrenceId != _occurrence)
                throw new InvalidOperationException("Only the original Step cleanup may release this fixture.");
            Close(phase.DeadlineUtcMs);
        }
        /// <summary>Close a local scope only. A phase-bound scope cannot be closed through IDisposable.</summary>
        public void Dispose()
        { if (_run != null) throw new InvalidOperationException("Use ReleaseAndVerify in the original Step cleanup."); Close(long.MaxValue); }
        private void Close(long deadline)
        {
            CheckThread();
            if (_releasing) throw new InvalidOperationException("Reentrant fixture release.");
            if (_closed) { if (_error != null) throw _error; return; }
            _releasing = true; var errors = new List<Exception>();
            try
            {
                for (int i = _entries.Count - 1; i >= 0; --i)
                {
                    var e = _entries[i];
                    try
                    {
                        if (Expired(deadline)) throw new TimeoutException("Skipped: original cleanup deadline elapsed.");
                        e.Release();
                        if (Expired(deadline)) throw new TimeoutException("Release returned after the original deadline; not verified.");
                        if (!e.Verify()) throw new InvalidOperationException("Release readback failed.");
                        if (Expired(deadline)) throw new TimeoutException("Readback returned after the original deadline.");
                    }
                    catch (Exception ex) { _unresolved.Add(e.Name); errors.Add(new InvalidOperationException(e.Name + ": " + ex.Message, ex)); }
                }
            }
            finally { _entries.Clear(); _closed = true; _releasing = false; }
            if (errors.Count != 0) throw _error = new AggregateException("Unverified fixture resources: " + string.Join(", ", _unresolved), errors);
        }
    }
}
