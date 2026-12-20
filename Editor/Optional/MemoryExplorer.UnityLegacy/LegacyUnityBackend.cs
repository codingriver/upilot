// SPDX-License-Identifier: MIT
#if UNITY_2022_3_OR_NEWER
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using Unity.Profiling.Memory;

namespace CodingRiver.UPilot.MemoryExplorer
{
    [InitializeOnLoad]
    internal sealed class LegacyUnityBackend : IMemoryCaptureBackend
    {
        private const string PendingKey = "UPilot.MemoryExplorer.CapturePending.v1";
        private bool _pending;
        [Serializable] private sealed class CaptureReceipt
        {
            public string taskId, target, targetIdentity, path, state, acceptedAtUtc;
            public long monotonicDispatchTimestamp, originalDeadlineTimestamp;
            public double originalTimeoutSeconds, remainingSecondsAtDispatch;
        }
        public string Name => "UnityPublicAPI.ExperimentalPackedSnapshot";
        public bool CanImport => true;
        public bool CapturePending => _pending;
        static LegacyUnityBackend()
        {
            if (AssetDatabase.IsAssetImportWorkerProcess()) return;
            MemoryPluginRuntime.Backend = new LegacyUnityBackend { _pending = SessionState.GetBool(PendingKey, false) };
        }
        public Task<string> Capture(string taskId, string path, string target, MemoryWorkBudget budget, CancellationToken token)
        {
            budget.Check();
            if (!Guid.TryParse(taskId, out _)) throw new ArgumentException("CAPTURE_TASK_ID_INVALID");
            if (_pending) throw new InvalidOperationException("Prior native capture termination is unverified. No replacement capture will be dispatched.");
            if (target != "Editor") throw new NotSupportedException("This adapter only admits an explicitly selected Editor target.");
            string identity = UnityEditorInternal.ProfilerDriver.GetConnectionIdentifier(UnityEditorInternal.ProfilerDriver.connectedProfiler);
            if (identity == null || !identity.StartsWith("Editor", StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Select the Editor in Unity Profiler before capturing; no target fallback is performed.");
            var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var reportFailure = MemoryPluginRuntime.CaptureFailureReporter(taskId);
            var cancellation = token.Register(() => completion.TrySetCanceled());
            _pending = true; SessionState.SetBool(PendingKey, true);
            SessionState.SetString(PendingKey + ".path", path);
            var receipt = new CaptureReceipt { taskId = taskId, target = target, targetIdentity = identity, path = path,
                state = "pending", acceptedAtUtc = DateTime.UtcNow.ToString("O"), monotonicDispatchTimestamp = System.Diagnostics.Stopwatch.GetTimestamp(),
                originalDeadlineTimestamp = budget.DeadlineTimestamp,
                originalTimeoutSeconds = budget.TimeoutSeconds, remainingSecondsAtDispatch = Math.Max(0, budget.TimeoutSeconds - budget.ElapsedSeconds) };
            SessionState.SetString(PendingKey + ".receipt", JsonUtility.ToJson(receipt));
            try
            {
                Unity.Profiling.Memory.MemoryProfiler.TakeSnapshot(path, (receivedPath, success) => {
                    _pending = false; SessionState.SetBool(PendingKey, false); cancellation.Dispose();
                    receipt.state = success ? "callbackSucceeded" : "callbackFailed";
                    SessionState.SetString(PendingKey + ".receipt", JsonUtility.ToJson(receipt));
                    bool matchingCapture = false;
                    try
                    {
                        if (!success || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(receivedPath), StringComparison.OrdinalIgnoreCase)) throw new IOException("Native snapshot callback failed or returned a different output path.");
                        string current = UnityEditorInternal.ProfilerDriver.GetConnectionIdentifier(UnityEditorInternal.ProfilerDriver.connectedProfiler);
                        if (current != identity) throw new InvalidOperationException("Capture target identity changed during capture.");
                        MemoryPluginRuntime.CaptureFinished(taskId, true);
                        matchingCapture = true;
                        budget.Check();
                        completion.TrySetResult(receivedPath);
                    }
                    catch (OperationCanceledException) { completion.TrySetCanceled(); }
                    catch (Exception ex)
                    {
                        if (!matchingCapture) MemoryPluginRuntime.CaptureFinished(taskId, false);
                        reportFailure(ex, completion.TrySetException(ex));
                    }
                }, CaptureFlags.ManagedObjects | CaptureFlags.NativeObjects);
            }
            catch (Exception ex)
            {
                // Dispatch may have reached native code; preserve unknown native ownership.
                cancellation.Dispose(); reportFailure(ex, completion.TrySetException(ex));
            }
            return completion.Task;
        }
        public PackedMemorySnapshot Import(string path, MemoryWorkBudget budget, long allocationLimit)
        {
            budget.Check();
            using (var source = UnityEditor.Profiling.Memory.Experimental.PackedMemorySnapshot.Load(path))
            {
                if (source == null) throw new InvalidDataException("Unity could not read this raw snapshot format.");
                var allocation = new ConversionAllocation(budget, allocationLimit, new FileInfo(path).Length);
                var snapshot = new PackedMemorySnapshot { WorkBudget = budget, AllocationLimit = allocationLimit, NativeSizesWereLegacy32Bit = false,
                    header = new PackedMemorySnapshotHeader { snapshotMagic = 'p' << 24 | 'a' << 16 | 'e' << 8 | 'h', snapshotVersion = 2, editorVersion = "unknown", editorPlatform = "unknown", comment = "Imported by Unity public experimental file reader; historical producer metadata not asserted." } };
                snapshot.nativeTypes = LegacyUnityConversion.ConvertPackedNativeType(source, allocation); budget.Check();
                snapshot.nativeObjects = LegacyUnityConversion.ConvertPackedNativeUnityEngineObject(source, allocation); budget.Check();
                snapshot.gcHandles = LegacyUnityConversion.ConvertPackedGCHandle(source, allocation); budget.Check();
                snapshot.connections = LegacyUnityConversion.ConvertPackedConnection(source, allocation); budget.Check();
                snapshot.managedHeapSections = LegacyUnityConversion.ConvertPackedMemorySection(source, allocation); budget.Check();
                snapshot.managedTypes = LegacyUnityConversion.ConvertPackedManagedType(source, allocation); budget.Check();
                snapshot.virtualMachineInformation = LegacyUnityConversion.ConvertPackedVirtualMachineInformation(source, allocation);
                snapshot.ValidateImportedTables();
                snapshot.CoverageWarnings.Add("Raw-format adapter runtime compatibility requires fixture/real-capture validation. Managed graph coverage is partial.");
                return snapshot;
            }
        }
    }
}
#endif
