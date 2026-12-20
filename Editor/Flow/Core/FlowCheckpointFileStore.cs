using System;
using System.IO;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>
    /// Worker-only exact-byte port. The owner supplies one writer, original identities/deadlines and a
    /// thread-safe guard. A guard cannot recall OS IO, and predecessor comparison is not filesystem CAS.
    /// </summary>
    public sealed class FlowCheckpointFileStore
    {
        private const int ChunkBytes = 16 * 1024;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly string _path;
        private readonly IFlowCheckpointFileIO _io;

        /// <summary>Captures the path's resolved absolute spelling once, including when given a relative path.</summary>
        public FlowCheckpointFileStore(string path) : this(path, new FlowCheckpointPhysicalFileIO()) { }

        internal FlowCheckpointFileStore(string path, IFlowCheckpointFileIO io)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A checkpoint path is required.", nameof(path));
            _path = Path.GetFullPath(path);
            _io = io ?? throw new ArgumentNullException(nameof(io));
        }

        /// <summary>Caller freezes/detaches its input before this call; codec copying is not concurrent snapshotting.</summary>
        public FlowPreparedCheckpoint Prepare(FlowSuiteCheckpointV2 ownerFrozenCheckpoint, Action checkOriginalOwner) =>
            PrepareCore(ownerFrozenCheckpoint, checkOriginalOwner, false);

        internal FlowPreparedCheckpoint PrepareOwned(FlowSuiteCheckpointV2 ownerFrozenCheckpoint, Action checkOriginalOwner) =>
            PrepareCore(ownerFrozenCheckpoint, checkOriginalOwner, true);

        private FlowPreparedCheckpoint PrepareCore(FlowSuiteCheckpointV2 ownerFrozenCheckpoint,
            Action checkOriginalOwner, bool exclusivelyOwned)
        {
            RequireGuard(checkOriginalOwner);
            checkOriginalOwner();
            if (ownerFrozenCheckpoint == null) throw new ArgumentNullException(nameof(ownerFrozenCheckpoint));
            if (string.IsNullOrWhiteSpace(ownerFrozenCheckpoint.commitId))
                throw new InvalidDataException("FLOW_CHECKPOINT_FILE_COMMIT_ID_REQUIRED");
            string commitId = ownerFrozenCheckpoint.commitId;
            var codec = new FlowV2PersistenceCodec();
            string json = exclusivelyOwned ? codec.SerializeOwnedSuiteCheckpoint(ownerFrozenCheckpoint, false)
                : codec.SerializeSuiteCheckpoint(ownerFrozenCheckpoint, false);
            checkOriginalOwner();
            int byteCount = Utf8.GetByteCount(json);
            if (byteCount > FlowCheckpointJsonPreflight.MaximumUtf8Bytes)
                throw new InvalidDataException("FLOW_CHECKPOINT_FILE_BYTES_LIMIT");
            byte[] bytes = Utf8.GetBytes(json);
            checkOriginalOwner();
            var prepared = new FlowPreparedCheckpoint(_path, commitId, bytes);
            checkOriginalOwner();
            return prepared;
        }

        /// <summary>Reads only this target's complete original bytes; corrupt/legacy bytes remain a physical observation.</summary>
        public FlowCheckpointFileSnapshot Read(Action checkOriginalOwner)
        {
            RequireGuard(checkOriginalOwner);
            checkOriginalOwner();
            CheckSafePath(_path, checkOriginalOwner);
            Stream stream;
            try { stream = _io.OpenRead(_path); }
            catch (FileNotFoundException) { checkOriginalOwner(); return new FlowCheckpointFileSnapshot(_path, null); }
            catch (DirectoryNotFoundException) { checkOriginalOwner(); return new FlowCheckpointFileSnapshot(_path, null); }
            byte[] bytes = ReadComplete(stream, checkOriginalOwner);
            checkOriginalOwner();
            var snapshot = new FlowCheckpointFileSnapshot(_path, bytes);
            checkOriginalOwner();
            return snapshot;
        }

        /// <summary>One commit attempt. Failed/unknown attempts and remaining temp files are never replayed or cleaned here.</summary>
        public FlowCheckpointFileSnapshot WritePrepared(FlowPreparedCheckpoint prepared,
            FlowCheckpointFileSnapshot expectedPredecessor, Action checkOriginalOwner)
        {
            string temporary = null;
            bool attempted = false, returned = false;
            try
            {
                RequireGuard(checkOriginalOwner);
                checkOriginalOwner();
                if (prepared == null) throw new ArgumentNullException(nameof(prepared));
                RequirePath(prepared.StorePath);
                if (prepared.ByteCount > FlowCheckpointJsonPreflight.MaximumUtf8Bytes)
                    throw new InvalidDataException("FLOW_CHECKPOINT_FILE_BYTES_LIMIT");
                if (expectedPredecessor == null) throw new ArgumentNullException(nameof(expectedPredecessor));
                RequirePath(expectedPredecessor.StorePath);
                // Keep the original commit's deterministic CreateNew file beside its target,
                // without duplicating a long target filename in the temporary path. The
                // full target identity prevents same-directory/same-commit collisions.
                temporary = Path.Combine(Path.GetDirectoryName(_path), ".upilot-"
                    + FlowCheckpointFileBytes.Hash(Utf8.GetBytes(_path + "\n" + prepared.CommitId)) + ".tmp");
                CheckSafePath(_path, checkOriginalOwner);
                CheckSafePath(temporary, checkOriginalOwner);
                RequirePredecessor(expectedPredecessor, checkOriginalOwner);
                checkOriginalOwner();
                _io.CreateDirectory(Path.GetDirectoryName(_path));
                checkOriginalOwner();
                CheckSafePath(_path, checkOriginalOwner);
                CheckSafePath(temporary, checkOriginalOwner);
                WriteTemporary(temporary, prepared.GetBytes(), checkOriginalOwner);
                CheckSafePath(temporary, checkOriginalOwner);
                RequirePredecessor(expectedPredecessor, checkOriginalOwner);
                checkOriginalOwner();
                attempted = true;
                if (expectedPredecessor.Exists) _io.Replace(temporary, _path);
                else _io.Move(temporary, _path);
                returned = true;
                checkOriginalOwner();
                var observed = Read(checkOriginalOwner);
                if (!prepared.Matches(observed)) throw new InvalidDataException("FLOW_CHECKPOINT_FILE_READBACK_MISMATCH");
                checkOriginalOwner();
                return observed;
            }
            catch (Exception original)
            {
                throw new FlowCheckpointFileWriteException(_path, temporary, prepared, attempted, returned, original);
            }
        }

        /// <summary>Read-only observation of the original candidate. A match does not reopen an expired operation.</summary>
        public FlowCheckpointFileSnapshot ObservePrepared(FlowPreparedCheckpoint prepared, Action checkOriginalOwner)
        {
            RequireGuard(checkOriginalOwner);
            checkOriginalOwner();
            if (prepared == null) throw new ArgumentNullException(nameof(prepared));
            RequirePath(prepared.StorePath);
            var observed = Read(checkOriginalOwner);
            if (!prepared.Matches(observed)) throw new InvalidDataException("FLOW_CHECKPOINT_FILE_OBSERVATION_MISMATCH");
            checkOriginalOwner();
            return observed;
        }

        private void RequirePredecessor(FlowCheckpointFileSnapshot expected, Action guard)
        {
            var actual = Read(guard);
            if (!expected.Matches(actual)) throw new InvalidDataException("FLOW_CHECKPOINT_FILE_PREDECESSOR_MISMATCH");
            guard();
        }

        private void WriteTemporary(string path, byte[] bytes, Action guard)
        {
            guard();
            Stream stream = _io.CreateNew(path);
            Exception primary = null;
            try
            {
                guard();
                for (int offset = 0; offset < bytes.Length;)
                {
                    guard();
                    int count = Math.Min(ChunkBytes, bytes.Length - offset);
                    stream.Write(bytes, offset, count);
                    offset += count;
                    guard();
                }
                guard();
                _io.FlushToDisk(stream);
                guard();
            }
            catch (Exception error) { primary = error; throw; }
            finally { DisposePreserving(stream, primary); }
            guard();
        }

        private static byte[] ReadComplete(Stream stream, Action guard)
        {
            Exception primary = null;
            try
            {
                guard();
                long length = stream.Length;
                guard();
                if (length < 0 || length > FlowCheckpointJsonPreflight.MaximumUtf8Bytes)
                    throw new InvalidDataException("FLOW_CHECKPOINT_FILE_BYTES_LIMIT");
                using (var output = new MemoryStream())
                {
                    var buffer = new byte[ChunkBytes];
                    while (true)
                    {
                        guard();
                        int count = stream.Read(buffer, 0, buffer.Length);
                        guard();
                        if (count < 0 || count > buffer.Length)
                            throw new InvalidDataException("FLOW_CHECKPOINT_FILE_READ_COUNT_INVALID");
                        if (count == 0) break;
                        if (output.Length > FlowCheckpointJsonPreflight.MaximumUtf8Bytes - count)
                            throw new InvalidDataException("FLOW_CHECKPOINT_FILE_BYTES_LIMIT");
                        output.Write(buffer, 0, count);
                    }
                    if (output.Length != length) throw new InvalidDataException("FLOW_CHECKPOINT_FILE_LENGTH_CHANGED");
                    guard();
                    return output.ToArray();
                }
            }
            catch (Exception error) { primary = error; throw; }
            finally { DisposePreserving(stream, primary); }
        }

        private void CheckSafePath(string path, Action guard)
        {
            bool target = true;
            for (string current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                guard();
                FileAttributes attributes;
                try { attributes = _io.GetAttributes(current); }
                catch (FileNotFoundException) { target = false; continue; }
                catch (DirectoryNotFoundException) { target = false; continue; }
                guard();
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("FLOW_CHECKPOINT_FILE_REPARSE_POINT");
                bool directory = (attributes & FileAttributes.Directory) != 0;
                if (target ? directory : !directory) throw new IOException("FLOW_CHECKPOINT_FILE_PATH_KIND");
                target = false;
            }
            guard();
        }

        private void RequirePath(string candidate)
        {
            if (!string.Equals(candidate, _path, StringComparison.Ordinal))
                throw new InvalidDataException("FLOW_CHECKPOINT_FILE_PATH_MISMATCH");
        }

        private static void RequireGuard(Action guard)
        { if (guard == null) throw new ArgumentNullException(nameof(guard)); }

        private static void DisposePreserving(Stream stream, Exception primary)
        {
            if (stream == null) return;
            try { stream.Dispose(); }
            catch (Exception closing)
            {
                if (primary != null) throw new AggregateException("FLOW_CHECKPOINT_FILE_IO_AND_CLOSE_FAILED", primary, closing);
                throw;
            }
        }
    }
}
