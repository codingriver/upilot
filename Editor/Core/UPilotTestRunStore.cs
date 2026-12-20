using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal static partial class UPilotTestRunStore
    {
        // Test-only fault boundary: production callers never assign this hook.
        internal static Action<string> BeforeAtomicReplaceForTests;
        internal static Action<string> BeforeActivePointerClearForTests;

        internal static void Save(string directory, TestRunResultPayload snapshot, bool active, bool clearActive)
        {
            ValidateRunGuid(snapshot?.runGuid);
            WithLock(directory, () => SaveLocked(directory, snapshot, active, clearActive));
        }

        // UTF supplies its run GUID only after Execute schedules the job. Persist ownership
        // first, before constructing an API or registering callbacks; never launch on IO failure.
        internal static void Admit(string directory, TestRunResultPayload admission)
        {
            ValidateRunGuid(admission?.runGuid);
            ValidateLifecycle(admission.serviceLifecycleId);
            if (!IsAdmission(admission) || !admission.runGuid.StartsWith("admission-", StringComparison.Ordinal)
                || !Guid.TryParseExact(admission.runGuid.Substring("admission-".Length), "N", out _))
                throw new ArgumentException("A distinct TestRuns admission identity is required.");
            WithLock(directory, () =>
            {
                RetirePreviousLifetimeLocked(directory, admission.serviceLifecycleId);
                if (File.Exists(Path.Combine(directory, UPilotOutputPaths.Files.ActiveRun)))
                    throw new IOException("A TestRuns owner in the current service lifetime already exists; runner start refused.");
                SaveLocked(directory, admission, true, false, admitting: true);
            });
        }

        internal static void RetirePreviousLifetime(string directory, string lifecycle)
        {
            ValidateLifecycle(lifecycle);
            WithLock(directory, () => RetirePreviousLifetimeLocked(directory, lifecycle));
        }

        private static void RetirePreviousLifetimeLocked(string directory, string lifecycle, Action checkOriginalOwner = null)
        {
            checkOriginalOwner?.Invoke();
            string activePath = Path.Combine(directory, UPilotOutputPaths.Files.ActiveRun);
            if (!File.Exists(activePath)) return;
            string owner = ReadSharedText(activePath).Trim();
            FrozenSnapshot previous;
            try
            {
                ValidateRunGuid(owner);
                previous = ReadOwnerIdentity(Path.Combine(directory, owner + ".json"));
                if (previous == null || previous.RunGuid != owner)
                    throw new IOException("The active pointer has no matching TestRuns snapshot.");
                ValidateLifecycle(previous.ServiceLifecycleId);
            }
            catch (Exception ex)
            {
                throw new IOException("Active TestRuns ownership is unconfirmed; runner start refused.", ex);
            }
            if (previous.ServiceLifecycleId == lifecycle) return;
            // Retire only the activity index. Results, cleanup evidence and deadlines stay
            // byte-for-byte history; no previous-lifetime work is restored or replayed.
            ClearOwnedPointer(activePath, owner, checkOriginalOwner);
        }

        private static void SaveLocked(string directory, TestRunResultPayload snapshot, bool active,
            bool clearActive, bool admitting = false)
        {
            // Legacy synchronous callers retain their exact write/sequence publication order.
            // New asynchronous owners freeze on the main thread and call SaveFrozen only.
            var frozen = Freeze(snapshot);
            SaveFrozenLocked(directory, frozen, active, clearActive, admitting, () => { },
                sequence => snapshot.snapshotSequence = sequence);
            snapshot.persistenceError = "";
        }

        private static bool IsAdmission(TestRunResultPayload snapshot) =>
            !string.IsNullOrEmpty(snapshot.runAdmissionId) && snapshot.runGuid == snapshot.runAdmissionId;

        private static void ClearOwnedPointer(string path, string owner, Action checkOriginalOwner = null)
        {
            checkOriginalOwner?.Invoke();
            if (!File.Exists(path) || ReadSharedText(path).Trim() != owner)
                throw new IOException("Active TestRuns pointer changed before commit.");
            BeforeActivePointerClearForTests?.Invoke(path);
            checkOriginalOwner?.Invoke();
            if (!File.Exists(path) || ReadSharedText(path).Trim() != owner)
                throw new IOException("Active TestRuns pointer changed before commit.");
            File.Delete(path);
        }

        private static void ValidateRunGuid(string runGuid)
        {
            if (string.IsNullOrWhiteSpace(runGuid) || runGuid.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || runGuid == "." || runGuid == "..")
                throw new ArgumentException("A safe runGuid file identity is required.");
        }

        private static void ValidateLifecycle(string lifecycle)
        {
            if (!Guid.TryParseExact(lifecycle, "N", out _))
                throw new IOException("A verified TestRuns service lifetime is required.");
        }

        private static void WithLock(string directory, Action action, Action checkOriginalOwner = null)
        {
            checkOriginalOwner?.Invoke();
            Directory.CreateDirectory(directory);
            using var hash = SHA256.Create();
            string key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(
                Path.GetFullPath(directory).ToUpperInvariant()))).Replace("-", "");
            using var mutex = new Mutex(false, "UPilot.TestRuns." + key);
            bool acquired;
            try { acquired = mutex.WaitOne(5000); }
            catch (AbandonedMutexException) { acquired = true; }
            if (!acquired) throw new IOException("Another TestRuns writer owns the persistence directory.");
            try { checkOriginalOwner?.Invoke(); action(); }
            finally { mutex.ReleaseMutex(); }
        }

        // Publish swaps the directory entry. An existing reader finishes on the original file.
        internal static string ReadSharedText(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        private static void WritePointerIfChanged(string path, string runGuid, Action checkOriginalOwner = null)
        {
            if (File.Exists(path) && string.Equals(ReadSharedText(path).Trim(), runGuid, StringComparison.Ordinal))
                return;
            AtomicWrite(path, runGuid, checkOriginalOwner);
        }

        private static SnapshotHeader ReadHeader(string path)
        {
            if (!File.Exists(path)) return default;
            var scanner = new JsonSnapshotHeaderScanner();
            byte[] buffer = new byte[16 * 1024];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete, buffer.Length, FileOptions.SequentialScan))
            {
                int count;
                while (!scanner.Complete && (count = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (int index = 0; index < count && !scanner.Complete; index++)
                        scanner.Accept(buffer[index]);
                }
            }
            scanner.FinishNumber();
            if (scanner.Complete)
            {
                return new SnapshotHeader
                {
                    exists = true,
                    snapshotSequence = scanner.SnapshotSequence,
                    endedAt = scanner.EndedAt,
                };
            }

            throw new InvalidDataException("Current TestRuns snapshot header is incomplete: " + path);
        }

        internal static TestRunResultPayload Read(string path)
        {
            if (!File.Exists(path)) return null;
            var snapshot = JsonUtility.FromJson<TestRunResultPayload>(ReadSharedText(path));
            if (snapshot == null) return null;
            string pointer = Path.Combine(Path.GetDirectoryName(path), UPilotOutputPaths.Files.ActiveRun);
            // A terminal candidate is not committed while its active pointer remains.
            // Read errors propagate: an unreadable pointer is not evidence of release.
            if (!(snapshot.cleanupSucceeded || snapshot.disposition != null) || !File.Exists(pointer)) return snapshot;
            var owner = ReadSharedText(pointer).Trim();
            if (owner == snapshot.runGuid || (!string.IsNullOrEmpty(snapshot.runAdmissionId) && owner == snapshot.runAdmissionId))
            {
                snapshot.status = "cleanup";
                snapshot.phase = "cleanup";
                snapshot.cleanupStatus = "committing";
                snapshot.cleanupPending = true;
                snapshot.cleanupSucceeded = false;
                snapshot.terminal = false;
                snapshot.isRunning = true;
                snapshot.unresolvedResources ??= new System.Collections.Generic.List<string>();
                if (!snapshot.unresolvedResources.Contains("run-guid:" + snapshot.runGuid))
                    snapshot.unresolvedResources.Add("run-guid:" + snapshot.runGuid);
            }
            return snapshot;
        }

        internal static void AtomicWrite(string path, string text, Action checkOriginalOwner = null)
        {
            checkOriginalOwner?.Invoke();
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                checkOriginalOwner?.Invoke();
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(text);
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                BeforeAtomicReplaceForTests?.Invoke(path);
                checkOriginalOwner?.Invoke();
                if (!File.Exists(path)) File.Move(temporary, path);
#if UNITY_EDITOR_WIN
                else UStatusSnapshotFile.Publish(temporary, path);
#else
                else File.Replace(temporary, path, null);
#endif
            }
            finally
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
        }

        private struct SnapshotHeader
        {
            internal bool exists;
            internal long snapshotSequence;
            internal long endedAt;
        }

        private sealed class JsonSnapshotHeaderScanner
        {
            private const string SnapshotSequenceName = "snapshotSequence";
            private const string EndedAtName = "endedAt";
            private int _depth;
            private bool _inString;
            private bool _escaped;
            private bool _capturingKey;
            private bool _expectingProperty;
            private bool _afterKey;
            private int _keyLength;
            private bool _snapshotKeyMatch;
            private bool _endedAtKeyMatch;
            private int _target;
            private bool _waitingForValue;
            private bool _parsingNumber;
            private bool _negative;
            private long _number;
            private bool _hasSnapshotSequence;
            private bool _hasEndedAt;

            internal long SnapshotSequence { get; private set; }
            internal long EndedAt { get; private set; }
            internal bool Complete => _hasSnapshotSequence && _hasEndedAt;

            internal void Accept(byte current)
            {
                if (_inString)
                {
                    if (_escaped)
                    {
                        _escaped = false;
                        if (_capturingKey) InvalidateKey();
                        return;
                    }
                    if (current == (byte)'\\')
                    {
                        _escaped = true;
                        return;
                    }
                    if (current == (byte)'"')
                    {
                        _inString = false;
                        if (_capturingKey)
                        {
                            _capturingKey = false;
                            _target = _snapshotKeyMatch && _keyLength == SnapshotSequenceName.Length ? 1
                                : _endedAtKeyMatch && _keyLength == EndedAtName.Length ? 2 : 0;
                            _afterKey = true;
                            _expectingProperty = false;
                        }
                        return;
                    }
                    if (_capturingKey) AcceptKeyByte(current);
                    return;
                }

                if (_parsingNumber)
                {
                    if (IsDigit(current))
                    {
                        _number = checked(_number * 10 + current - (byte)'0');
                        return;
                    }
                    FinishNumber();
                }

                if (_waitingForValue)
                {
                    if (IsWhitespace(current)) return;
                    if (current == (byte)'-')
                    {
                        _negative = true;
                        _parsingNumber = true;
                        _waitingForValue = false;
                        return;
                    }
                    if (IsDigit(current))
                    {
                        _number = current - (byte)'0';
                        _parsingNumber = true;
                        _waitingForValue = false;
                        return;
                    }
                    ResetTarget();
                }

                if (current == (byte)'"')
                {
                    _inString = true;
                    _capturingKey = _depth == 1 && _expectingProperty;
                    if (_capturingKey)
                    {
                        _keyLength = 0;
                        _snapshotKeyMatch = true;
                        _endedAtKeyMatch = true;
                    }
                    return;
                }

                if (current == (byte)'{' || current == (byte)'[')
                {
                    _depth++;
                    if (_depth == 1) _expectingProperty = true;
                    return;
                }
                if (current == (byte)'}' || current == (byte)']')
                {
                    _depth--;
                    return;
                }
                if (_depth != 1) return;
                if (_afterKey)
                {
                    if (IsWhitespace(current)) return;
                    _afterKey = false;
                    if (current == (byte)':' && _target != 0)
                    {
                        _waitingForValue = true;
                        return;
                    }
                    ResetTarget();
                }
                if (current == (byte)',')
                {
                    _expectingProperty = true;
                    ResetTarget();
                }
            }

            internal void FinishNumber()
            {
                if (!_parsingNumber) return;
                long value = _negative ? -_number : _number;
                if (_target == 1)
                {
                    SnapshotSequence = value;
                    _hasSnapshotSequence = true;
                }
                else if (_target == 2)
                {
                    EndedAt = value;
                    _hasEndedAt = true;
                }
                _parsingNumber = false;
                ResetTarget();
            }

            private void AcceptKeyByte(byte current)
            {
                if (_snapshotKeyMatch
                    && (_keyLength >= SnapshotSequenceName.Length || current != (byte)SnapshotSequenceName[_keyLength]))
                    _snapshotKeyMatch = false;
                if (_endedAtKeyMatch
                    && (_keyLength >= EndedAtName.Length || current != (byte)EndedAtName[_keyLength]))
                    _endedAtKeyMatch = false;
                _keyLength++;
            }

            private void InvalidateKey()
            {
                _snapshotKeyMatch = false;
                _endedAtKeyMatch = false;
                _keyLength++;
            }

            private void ResetTarget()
            {
                _afterKey = false;
                _waitingForValue = false;
                _negative = false;
                _number = 0;
                _target = 0;
            }

            private static bool IsWhitespace(byte value) => value == (byte)' ' || value == (byte)'\t'
                || value == (byte)'\r' || value == (byte)'\n';

            private static bool IsDigit(byte value) => value >= (byte)'0' && value <= (byte)'9';
        }
    }
}
