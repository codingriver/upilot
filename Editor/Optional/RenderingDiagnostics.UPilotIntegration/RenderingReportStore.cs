// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using UnityEngine;

namespace CodingRiver.UPilot.Rendering
{
    public static class RenderingReportStore
    {
        public static Task<RenderingExportStatus> WriteAsync(string project, string requestId, RenderingSnapshot snapshot, CancellationToken cancellation = default, double remainingSeconds = 15)
        {
            RenderingDiagnosticService.RequireId(requestId);
            // snapshot is detached on the main thread. The worker touches no live Unity objects.
            var clock = Stopwatch.StartNew();
            return Task.Run(() => {
                var result = new RenderingExportStatus { requestId = requestId, scanId = snapshot.request.requestId, terminal = true };
                string temporary = null;
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (clock.Elapsed.TotalSeconds >= remainingSeconds) throw new TimeoutException("Original rendering export budget expired before dispatch.");
                    string directory = UPilotOutputPaths.Resolve(UPilotOutputPaths.RenderingDiagnosticsReports + "/" + requestId, project);
                    UPilotOutputRetention.RequireSafePath(directory); Directory.CreateDirectory(directory);
                    temporary = Path.Combine(directory, "report.tmp"); string final = Path.Combine(directory, "report.json");
                    byte[] bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(snapshot, true));
                    cancellation.ThrowIfCancellationRequested();
                    if (clock.Elapsed.TotalSeconds >= remainingSeconds) throw new TimeoutException("Rendering export serialization budget expired.");
                    using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write(bytes, 0, bytes.Length); stream.Flush(true); }
                    using var hash = SHA256.Create(); string expected = BitConverter.ToString(hash.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
                    byte[] actual = File.ReadAllBytes(temporary); string observed = BitConverter.ToString(hash.ComputeHash(actual)).Replace("-", "").ToLowerInvariant();
                    if (expected != observed) throw new IOException("Rendering report readback hash mismatch.");
                    cancellation.ThrowIfCancellationRequested();
                    if (clock.Elapsed.TotalSeconds >= remainingSeconds) throw new TimeoutException("Rendering export IO budget expired before publication.");
                    UPilotOutputRetention.RequireSafePath(final); File.Move(temporary, final); temporary = null;
                    result.status = "completed"; result.path = final; result.sha256 = expected;
                    UPilotOutputRetention.Complete(project, "rendering-diagnostics", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), directories: new[] { directory });
                    if (clock.Elapsed.TotalSeconds >= remainingSeconds) { result.status = "timedOut"; result.reason = "Report was published, but post-publication retention exceeded the original export budget."; }
                }
                catch (OperationCanceledException) { result.status = "cancelled"; result.reason = "Original export publication eligibility was revoked; in-flight IO was observed under its original owner."; }
                catch (Exception error) { CodingRiver.UPilot.Logger.LogException(new IOException("[UPilot Rendering] Export " + requestId + " failed.", error)); result.status = error is TimeoutException ? "timedOut" : "failed"; result.reason = error.GetType().Name; }
                finally { if (temporary != null) try { if (File.Exists(temporary)) File.Delete(temporary); } catch (Exception cleanup) { CodingRiver.UPilot.Logger.LogException(cleanup); result.reason += "; temporary cleanup unverified"; } }
                return result;
            });
        }
    }
}
