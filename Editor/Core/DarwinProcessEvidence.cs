// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace CodingRiver.UPilot
{
    internal partial struct ServerProcessIdentity
    {
        public int pid, parentPid;
        public long createdAt;
        public string executable;
        public bool alive;
    }

    // Read-only libproc/sysctl observations. No native API here signals a process.
    internal static class DarwinProcessEvidence
    {
        private const string SystemLibrary = "/usr/lib/libSystem.B.dylib";
        private const int NoSuchProcess = 3, BsdInfo = 3, ListFds = 1, FdSocketInfo = 3;
        internal const int BsdSize = 136, FdSize = 8, SocketSize = 792;
        internal const int StartSecondsOffset = 120, StartMicrosecondsOffset = 128;
        internal const int SocketFamily = 184, SocketKind = 256, TcpState = 344, LocalPort = 268;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        [DllImport(SystemLibrary)]
        private static extern uint geteuid();
        [DllImport(SystemLibrary, SetLastError = true)]
        private static extern int proc_listpids(uint type, uint filter, [Out] int[] pids, int size);
        [DllImport(SystemLibrary, SetLastError = true)]
        private static extern int proc_name(int pid, [Out] byte[] name, uint size);
        [DllImport(SystemLibrary, SetLastError = true)]
        private static extern int proc_pidinfo(int pid, int flavor, ulong arg, [Out] byte[] buffer, int bytes);
        [DllImport(SystemLibrary, SetLastError = true)]
        private static extern int proc_pidfdinfo(int pid, int fd, int flavor, [Out] byte[] buffer, int bytes);
        [DllImport(SystemLibrary, SetLastError = true)]
        private static extern int proc_pidpath(int pid, [Out] byte[] buffer, uint bytes);
        [DllImport(SystemLibrary, SetLastError = true)]
        private static extern int sysctl(int[] name, uint count, [Out] byte[] value, ref UIntPtr bytes, IntPtr input, UIntPtr inputBytes);
        [DllImport(SystemLibrary, SetLastError = true)]
        private static extern IntPtr realpath([MarshalAs(UnmanagedType.LPUTF8Str)] string path, IntPtr output);
        [DllImport(SystemLibrary)]
        private static extern void free(IntPtr pointer);

        internal static IEnumerable<int> ListUserProcesses(MonotonicProbeBudget budget)
        {
            for (var capacity = 256; capacity <= 1024 * 1024; capacity *= 2)
            {
                budget.ThrowIfExpired("Darwin process enumeration expired.");
                var pids = new int[capacity];
                int bytes = proc_listpids(4, geteuid(), pids, checked(capacity * sizeof(int))); // PROC_UID_ONLY
                if (bytes <= 0) throw Error("proc_listpids", Marshal.GetLastWin32Error());
                if (bytes % sizeof(int) != 0 || bytes > capacity * sizeof(int))
                    throw new InvalidDataException("Invalid Darwin PID table.");
                if (bytes < capacity * sizeof(int)) return pids.Take(bytes / sizeof(int)).Where(pid => pid > 0);
            }
            throw new InvalidDataException("Darwin PID table exceeded the bounded buffer.");
        }

        internal static string ReadName(int pid)
        {
            var name = new byte[128];
            var size = proc_name(pid, name, (uint)name.Length);
            if (size <= 0)
            {
                var errno = Marshal.GetLastWin32Error();
                if (errno == NoSuchProcess) return null;
                throw Error("proc_name", errno);
            }
            if (size >= name.Length) throw new InvalidDataException("Truncated Darwin process name.");
            return Utf8.GetString(name, 0, size).TrimEnd('\0');
        }

        internal static string RealPath(string path)
        {
            var pointer = realpath(path, IntPtr.Zero);
            if (pointer == IntPtr.Zero) throw Error("realpath", Marshal.GetLastWin32Error());
            try { return Marshal.PtrToStringUTF8(pointer); }
            finally { free(pointer); }
        }

        internal static long CreatedAtTicks(long seconds, long microseconds)
        {
            if (seconds < 0 || microseconds < 0 || microseconds >= 1000000)
                throw new InvalidDataException("Darwin process start time is invalid.");
            return checked(621355968000000000L + seconds * TimeSpan.TicksPerSecond + microseconds * 10L);
        }

        internal static ServerProcessIdentity ReadCreationIdentity(int pid)
        {
            if (pid <= 0) throw new ArgumentOutOfRangeException(nameof(pid));
            var buffer = new byte[BsdSize];
            var count = proc_pidinfo(pid, BsdInfo, 0, buffer, buffer.Length);
            if (count <= 0)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == NoSuchProcess) return new ServerProcessIdentity { pid = pid };
                throw Error("proc_pidinfo(PROC_PIDTBSDINFO)", error);
            }
            if (count != BsdSize || BitConverter.ToInt32(buffer, 12) != pid)
                throw new InvalidDataException("Darwin returned incomplete process identity.");
            return new ServerProcessIdentity {
                pid = pid, parentPid = BitConverter.ToInt32(buffer, 16), alive = true,
                createdAt = CreatedAtTicks(BitConverter.ToInt64(buffer, StartSecondsOffset),
                    BitConverter.ToInt64(buffer, StartMicrosecondsOffset)),
            };
        }

        internal static long ReadCreatedAt(int pid)
        {
            var identity = ReadCreationIdentity(pid);
            if (!identity.alive) throw new InvalidOperationException("Darwin target process has exited.");
            return identity.createdAt;
        }

        internal static ServerProcessIdentity ReadIdentity(int pid)
        {
            var first = ReadCreationIdentity(pid);
            if (!first.alive) return first;
            var path = new byte[4096]; // PROC_PIDPATHINFO_MAXSIZE
            var count = proc_pidpath(pid, path, (uint)path.Length);
            if (count <= 0) throw Error("proc_pidpath", Marshal.GetLastWin32Error());
            if (count >= path.Length) throw new InvalidDataException("Darwin process executable path was truncated.");
            first.executable = Utf8.GetString(path, 0, count).TrimEnd('\0');
            if (!Path.IsPathRooted(first.executable)) throw new InvalidDataException("Darwin executable path is invalid.");
            RequireSame(first, ReadCreationIdentity(pid));
            return first;
        }

        private static void RequireSame(ServerProcessIdentity before, ServerProcessIdentity after)
        {
            if (!before.alive || !after.alive || before.pid != after.pid || before.createdAt != after.createdAt)
                throw new InvalidOperationException("Darwin process identity changed during observation.");
        }

        internal static string[] ReadArguments(int pid)
        {
            var first = ReadCreationIdentity(pid);
            if (!first.alive) throw new InvalidOperationException("Darwin target process has exited.");
            // KERN_ARGMAX is a system limit. KERN_PROCARGS2 size-only queries are not portable.
            var argMax = new byte[4];
            var bytes = (UIntPtr)4u;
            if (sysctl(new[] { 1, 8 }, 2, argMax, ref bytes, IntPtr.Zero, UIntPtr.Zero) != 0)
                throw Error("sysctl(KERN_ARGMAX)", Marshal.GetLastWin32Error());
            var capacity = BitConverter.ToInt32(argMax, 0);
            if (bytes.ToUInt64() != 4 || capacity <= 4 || capacity > 8 * 1024 * 1024)
                throw new InvalidDataException("Darwin returned an invalid argv size limit.");
            var buffer = new byte[capacity];
            try
            {
                bytes = (UIntPtr)(uint)capacity;
                if (sysctl(new[] { 1, 49, pid }, 3, buffer, ref bytes, IntPtr.Zero, UIntPtr.Zero) != 0)
                    throw Error("sysctl(KERN_PROCARGS2)", Marshal.GetLastWin32Error());
                var args = ParseArguments(buffer, checked((int)bytes.ToUInt64()));
                RequireSame(first, ReadCreationIdentity(pid));
                return args;
            }
            finally { Array.Clear(buffer, 0, buffer.Length); } // The kernel also supplies the environment.
        }

        // Diagnostic representation only. Identity comparisons consume the original array.
        internal static string DisplayArguments(string[] arguments) => string.Join(" ", arguments.Select(argument =>
            argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"')
                ? argument : "\"" + argument.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""));

        internal static string[] ParseArguments(byte[] buffer, int size)
        {
            if (size <= 4 || size > buffer.Length) throw new InvalidDataException("Truncated Darwin argv.");
            int argc = BitConverter.ToInt32(buffer, 0), end = Array.IndexOf(buffer, (byte)0, 4, size - 4);
            if (argc < 1 || end <= 4) throw new InvalidDataException("Invalid Darwin argv header.");
            int cursor = end;
            while (cursor < size && buffer[cursor] == 0) cursor++;
            if (argc > size - cursor) throw new InvalidDataException("Invalid Darwin argc.");
            var args = new string[argc];
            for (int index = 0; index < args.Length; ++index)
            {
                end = Array.IndexOf(buffer, (byte)0, cursor, size - cursor);
                if (end < cursor) throw new InvalidDataException("Truncated Darwin argument.");
                args[index] = Utf8.GetString(buffer, cursor, end - cursor);
                cursor = end + 1;
            }
            return args;
        }

        internal static List<int> ReadListeningPorts(int pid, MonotonicProbeBudget budget, CancellationToken token = default)
        {
            void Check() { token.ThrowIfCancellationRequested(); budget.ThrowIfExpired("Darwin listener observation expired."); }
            Check();
            var first = ReadCreationIdentity(pid);
            if (!first.alive) throw new InvalidOperationException("Darwin target process has exited.");
            var fds = ReadDescriptors(pid, Check);
            var ports = new HashSet<int>();
            var socket = new byte[SocketSize];
            foreach (var fd in fds)
            {
                Check();
                var count = proc_pidfdinfo(pid, fd, FdSocketInfo, socket, socket.Length);
                if (count <= 0) throw Error("proc_pidfdinfo(PROC_PIDFDSOCKETINFO)", Marshal.GetLastWin32Error());
                if (count != socket.Length) throw new InvalidDataException("Darwin returned incomplete socket evidence.");
                var family = BitConverter.ToInt32(socket, SocketFamily);
                if ((family != 2 && family != 30) || BitConverter.ToInt32(socket, SocketKind) != 2 ||
                    BitConverter.ToInt32(socket, TcpState) != 1) continue; // AF_INET/AF_INET6, SOCKINFO_TCP, TCPS_LISTEN
                var port = (socket[LocalPort] << 8) | socket[LocalPort + 1];
                if (port == 0) throw new InvalidDataException("Darwin returned an invalid TCP listening port.");
                ports.Add(port);
            }
            RequireSame(first, ReadCreationIdentity(pid));
            Check();
            return ports.OrderBy(port => port).ToList();
        }

        private static List<int> ReadDescriptors(int pid, Action check)
        {
            int capacity = 64 * FdSize;
            // Re-read a full buffer: libproc may return only the descriptors that fit.
            while (capacity <= 8 * 1024 * 1024)
            {
                check();
                var buffer = new byte[capacity];
                int count = proc_pidinfo(pid, ListFds, 0, buffer, capacity);
                if (count <= 0) throw Error("proc_pidinfo(PROC_PIDLISTFDS)", Marshal.GetLastWin32Error());
                if (count > capacity || count % FdSize != 0) throw new InvalidDataException("Invalid Darwin descriptor table.");
                if (count == capacity) { capacity *= 2; continue; }
                var descriptors = new List<int>();
                for (int row = 0; row < count; row += FdSize)
                    if (BitConverter.ToInt32(buffer, row + 4) == 2) descriptors.Add(BitConverter.ToInt32(buffer, row));
                return descriptors;
            }
            throw new InvalidDataException("Darwin descriptor table exceeded the bounded buffer.");
        }

        private static Win32Exception Error(string operation, int errno) =>
            new Win32Exception(errno, operation + " failed (errno=" + errno + ").");
    }
}
