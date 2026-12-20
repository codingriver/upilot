// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.MemoryExplorer;
using NUnit.Framework;

namespace CodingRiver.UPilot.Tests.MemoryExplorer
{
    /// <summary>Run explicitly: this fixture requests one real Editor snapshot, never a retry.</summary>
    public sealed class MemoryCaptureProviderTests
    {
        [Test, Category("MemoryCaptureAcceptance")]
        public async Task OneEditorCaptureHasMatchingReceiptAndCanBeImportedWithinBudget()
        {
            var backend = MemoryPluginRuntime.Backend;
            Assert.That(backend, Is.Not.Null, "No API-compatible capture backend was compiled.");
            Assert.That(backend.CapturePending, Is.False, "Prior native capture is unresolved; do not retry it.");
            string directory = Path.Combine(Path.GetTempPath(), "upilot-memory-acceptance-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(directory, "capture.snap");
            using (var cancel = new CancellationTokenSource())
            {
                var budget = new MemoryWorkBudget(600, cancel.Token);
                var deadline = Task.Delay(TimeSpan.FromSeconds(600));
                Task<string> capture = null;
                Task<PackedMemorySnapshot> import = null;
                bool succeeded = false;
                try
                {
                    await Task.Run(() => Directory.CreateDirectory(directory));
                    capture = backend.Capture(Guid.NewGuid().ToString("D"), path, "Editor", budget, cancel.Token);
                    await Task.WhenAny(capture, deadline);
                    Assert.That(capture.IsCompleted, Is.True, "Native capture observation expired; original provider occupancy remains authoritative.");
                    string received;
                    try { received = await capture; }
                    catch (OperationCanceledException) { Assert.Fail("Capture unexpectedly cancelled."); return; }
                    Assert.That(Path.GetFullPath(received), Is.EqualTo(Path.GetFullPath(path)));
                    Assert.That(backend.CapturePending, Is.False);
                    UnityEngine.Debug.Log("Memory acceptance captured original evidence: " + path);
                    import = Task.Run(() => {
                        budget.Check(); var info = new FileInfo(path);
                        if (!info.Exists || info.Length == 0) throw new InvalidDataException("Capture callback did not produce a nonempty file.");
                        if (info.Length > (536870912L - 32L * 1024 * 1024) / 4)
                            throw new InvalidDataException("Captured source exceeds the current adapter's conservative 512MiB resident estimate. Capture succeeded; full import was not validated.");
                        var snapshot = backend.Import(path, budget, 536870912);
                        snapshot.WorkBudget = budget; snapshot.Initialize(); budget.Check();
                        CanonicalSnapshotFile.Write(Path.Combine(directory, "snapshot.upmem"), snapshot, MemoryFileIO.Hash(path, budget), info.Length, budget);
                        return snapshot;
                    }, cancel.Token);
                    await Task.WhenAny(import, deadline);
                    Assert.That(import.IsCompleted, Is.True, "Original import is still running; do not replay it.");
                    PackedMemorySnapshot result;
                    try { result = await import; }
                    catch (OperationCanceledException) { Assert.Fail("Import unexpectedly cancelled."); return; }
                    Assert.That(result.virtualMachineInformation.pointerSize, Is.EqualTo(4).Or.EqualTo(8));
                    Assert.That(result.nativeObjects.Length, Is.GreaterThan(0));
                    Assert.That(result.managedTypes.Length, Is.GreaterThan(0));
                    Assert.That(result.managedObjects.Length, Is.GreaterThan(0), "A parsed type table alone does not establish managed-object decoding.");
                    Assert.That(result.gcHandles.Length, Is.GreaterThan(0));
                    int connectedHandle = Array.FindIndex(result.gcHandles, handle => handle.managedObjectsArrayIndex >= 0
                        && handle.managedObjectsArrayIndex < result.managedObjects.Length
                        && result.managedObjects[handle.managedObjectsArrayIndex].address == handle.target);
                    Assert.That(connectedHandle, Is.GreaterThanOrEqualTo(0), "At least one captured GC handle must resolve to the exact captured managed target address.");
                    var edges = new System.Collections.Generic.List<PackedConnection>();
                    result.QueryConnections(new MemoryObjectKey(1, connectedHandle), edges, null);
                    Assert.That(edges.Any(edge => edge.toKind == PackedConnection.Kind.Managed
                        && edge.to == result.gcHandles[connectedHandle].managedObjectsArrayIndex), Is.True, "The derived graph must expose the matching GCHandle-to-managed edge.");
                    succeeded = true;
                }
                finally
                {
                    cancel.Cancel();
                    if (import != null && !import.IsCompleted) await Task.WhenAny(import, deadline);
                    if (capture != null && !capture.IsCompleted) await Task.WhenAny(capture, deadline);
                    bool released = !backend.CapturePending && (import == null || import.IsCompleted) && (capture == null || capture.IsCompleted);
                    // Keep pending native outputs for diagnosis; no deletion while the API might still own the path.
                    if (released && succeeded)
                    {
                        try { await Task.Run(() => { if (Directory.Exists(directory)) Directory.Delete(directory, true); }); }
                        catch (Exception error) { UnityEngine.Debug.LogException(error); }
                    }
                    else if (!released) UnityEngine.Debug.LogError("Memory acceptance cleanup is unverified; preserved original workspace: " + directory);
                    else UnityEngine.Debug.Log("Memory acceptance failed; retained original source for offline verification: " + directory);
                }
            }
        }
    }
}
