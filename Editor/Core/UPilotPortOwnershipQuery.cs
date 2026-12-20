// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace CodingRiver.UPilot
{
    internal enum PortOwnershipQueryOutcome
    {
        Unknown, Succeeded, DeadlineElapsed, NativeError, InvalidData,
        BufferLimitExceeded, QueryFailed, UnsupportedPlatform,
    }

    internal sealed class PortOwnershipReadResult
    {
        internal PortOwnershipQueryOutcome Outcome;
        internal string Stage = "before_query";
        internal long ElapsedMs, DeadlineUtcMs, RemainingBudgetMs;
        internal int? OsError;
        internal Exception Exception;
        internal Dictionary<int, List<int>> PortsByPid = new();
        internal bool Success => Outcome == PortOwnershipQueryOutcome.Succeeded;
        internal string SafeDetail => $"provider=GetExtendedTcpTable outcome={Outcome} stage={Stage} elapsedMs={ElapsedMs} " +
            $"deadlineUtcMs={(DeadlineUtcMs > 0 ? DeadlineUtcMs.ToString() : "unknown")} remainingBudgetMs={RemainingBudgetMs} " +
            $"osError={OsError?.ToString() ?? "unknown"}";
    }

    // Read-only transport evidence; lifecycle admission and all process effects remain with the Manager.
    internal static class UPilotPortOwnershipQuery
    {
        internal const int Ipv4 = 2, Ipv6 = 23;
        private const uint Success = 0, InsufficientBuffer = 122;
        private const int MaximumBufferBytes = 16 * 1024 * 1024, MaximumBufferAttempts = 4;
        private const int OwnerPidListeners = 3, ListenState = 2;

        // A per-call observation seam, never a mutable process-wide replacement.
        internal delegate uint NativeQuery(IntPtr buffer, ref uint size, int addressFamily);

        internal static PortOwnershipReadResult Read(MonotonicProbeBudget budget, CancellationToken token = default) =>
            Read(budget, token, null);

        internal static PortOwnershipReadResult Read(MonotonicProbeBudget budget, CancellationToken token, NativeQuery query)
        {
            var started = Stopwatch.GetTimestamp();
            var result = new PortOwnershipReadResult { DeadlineUtcMs = budget.DiagnosticDeadlineUtcMs };
            try
            {
                CheckBudget(budget, token);
#if !UNITY_EDITOR_WIN
                if (query == null)
                {
                    result.Outcome = PortOwnershipQueryOutcome.UnsupportedPlatform;
                    result.Exception = new PlatformNotSupportedException("Native TCP owner queries require Windows.");
                    return result;
                }
#endif
                query ??= QueryNative;
                var ports = new Dictionary<int, List<int>>();
                if (!ReadFamily(Ipv4, ports, budget, token, query, result) ||
                    !ReadFamily(Ipv6, ports, budget, token, query, result)) return result;
                CheckBudget(budget, token);
                result.PortsByPid = ports;
                result.Stage = "completed";
                result.Outcome = PortOwnershipQueryOutcome.Succeeded;
                return result;
            }
            catch (ThreadAbortException) { throw; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                result.Exception = ex;
                result.OsError = (ex as Win32Exception)?.NativeErrorCode;
                result.Outcome = ex is TimeoutException ? PortOwnershipQueryOutcome.DeadlineElapsed :
                    ex is InvalidDataException ? PortOwnershipQueryOutcome.InvalidData : PortOwnershipQueryOutcome.QueryFailed;
                return result;
            }
            finally
            {
                result.ElapsedMs = (long)((Stopwatch.GetTimestamp() - started) * (1000d / Stopwatch.Frequency));
                result.RemainingBudgetMs = budget.RemainingMilliseconds();
                // A failed second family or late result must never expose a successful partial snapshot.
                if (!result.Success) result.PortsByPid.Clear();
            }
        }

        private static bool ReadFamily(int family, Dictionary<int, List<int>> ports, MonotonicProbeBudget budget,
            CancellationToken token, NativeQuery query, PortOwnershipReadResult result)
        {
            var name = family == Ipv4 ? "ipv4" : "ipv6";
            result.Stage = name + "_size";
            CheckBudget(budget, token);
            uint required = 0;
            var code = query(IntPtr.Zero, ref required, family);
            CheckBudget(budget, token);
            if (code != InsufficientBuffer && code != Success) return NativeFailure(result, code);

            for (var attempt = 0; attempt < MaximumBufferAttempts; ++attempt)
            {
                CheckBudget(budget, token);
                if (required < sizeof(uint) || required > MaximumBufferBytes)
                    return Fail(result, PortOwnershipQueryOutcome.BufferLimitExceeded,
                        new InvalidDataException("Native TCP owner table returned an invalid buffer size."));
                var capacity = required;
                var buffer = Marshal.AllocHGlobal((int)capacity);
                try
                {
                    result.Stage = name + "_read";
                    CheckBudget(budget, token);
                    code = query(buffer, ref required, family);
                    // The synchronous OS call is not interruptible; late evidence is discarded here.
                    CheckBudget(budget, token);
                    if (code == InsufficientBuffer)
                    {
                        result.Stage = name + "_resize";
                        if (required <= capacity)
                            return Fail(result, PortOwnershipQueryOutcome.InvalidData,
                                new InvalidDataException("Native TCP owner table requested no buffer growth."));
                        continue;
                    }
                    if (code != Success) return NativeFailure(result, code);
                    if (required < sizeof(uint) || required > capacity)
                        return Fail(result, PortOwnershipQueryOutcome.InvalidData,
                            new InvalidDataException("Native TCP owner table exceeded its allocated buffer."));
                    result.Stage = name + "_parse";
                    ParseTable(buffer, required, family, ports, budget, token);
                    return true;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            result.Stage = name + "_resize_limit";
            return Fail(result, PortOwnershipQueryOutcome.BufferLimitExceeded,
                new InvalidDataException("Native TCP owner table kept changing beyond the bounded resize limit."));
        }

        private static void ParseTable(IntPtr buffer, uint bytes, int family, Dictionary<int, List<int>> ports,
            MonotonicProbeBudget budget, CancellationToken token)
        {
            // MIB_TCPROW_OWNER_PID is six DWORDs. MIB_TCP6ROW_OWNER_PID is fourteen DWORDs;
            // every field has DWORD alignment, so both tables begin their first row at byte 4.
            var rowBytes = family == Ipv4 ? 24 : 56;
            var stateOffset = family == Ipv4 ? 0 : 48;
            var portOffset = family == Ipv4 ? 8 : 20;
            var pidOffset = family == Ipv4 ? 20 : 52;
            var count = unchecked((uint)Marshal.ReadInt32(buffer));
            if (count > (bytes - sizeof(uint)) / rowBytes)
                throw new InvalidDataException("Native TCP owner table was truncated.");
            for (var index = 0; index < count; ++index)
            {
                CheckBudget(budget, token);
                var offset = checked(sizeof(uint) + index * rowBytes);
                if (Marshal.ReadInt32(buffer, offset + stateOffset) != ListenState) continue;
                var nativePort = unchecked((uint)Marshal.ReadInt32(buffer, offset + portOffset));
                // DWORD port fields contain a network-order unsigned short in their first two bytes.
                var port = (int)(((nativePort & 0xff) << 8) | ((nativePort >> 8) & 0xff));
                var pid = unchecked((uint)Marshal.ReadInt32(buffer, offset + pidOffset));
                if (port == 0 || pid > int.MaxValue)
                    throw new InvalidDataException("Native TCP owner table contained an invalid listener identity.");
                if (!ports.TryGetValue((int)pid, out var listening)) ports.Add((int)pid, listening = new List<int>());
                if (!listening.Contains(port)) listening.Add(port);
            }
        }

        private static void CheckBudget(MonotonicProbeBudget budget, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            budget.ThrowIfExpired("Native TCP owner query exceeded its original probe deadline.");
        }

        private static bool NativeFailure(PortOwnershipReadResult result, uint code)
        {
            result.OsError = unchecked((int)code);
            return Fail(result, PortOwnershipQueryOutcome.NativeError, new Win32Exception(unchecked((int)code)));
        }

        private static bool Fail(PortOwnershipReadResult result, PortOwnershipQueryOutcome outcome, Exception exception)
        {
            result.Outcome = outcome;
            result.Exception = exception;
            return false;
        }

        private static uint QueryNative(IntPtr buffer, ref uint size, int family) =>
            GetExtendedTcpTable(buffer, ref size, false, family, OwnerPidListeners, 0);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref uint size, [MarshalAs(UnmanagedType.Bool)] bool order,
            int addressFamily, int tableClass, uint reserved);
    }
}
