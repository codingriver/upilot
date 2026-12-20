using System;
using System.IO;
using System.Security.Cryptography;

namespace CodingRiver.UPilot.Flow.Core
{
    /// <summary>Detached exact bytes, not semantic validation or an execution receipt.
    /// GetBytes and Decode can allocate large buffers and must also be called on the caller's worker.</summary>
    public sealed class FlowPreparedCheckpoint
    {
        private readonly byte[] _bytes;
        public bool IsJournal { get; }
        public string StorePath { get; }
        public string CommitId { get; }
        public int ByteCount => _bytes.Length;
        public string Sha256 { get; }

        internal FlowPreparedCheckpoint(string storePath, string commitId, byte[] bytes, bool journal = false)
        {
            StorePath = storePath ?? throw new ArgumentNullException(nameof(storePath));
            CommitId = commitId ?? throw new ArgumentNullException(nameof(commitId));
            _bytes = (byte[])(bytes ?? throw new ArgumentNullException(nameof(bytes))).Clone();
            IsJournal = journal;
            Sha256 = journal ? "" : FlowCheckpointFileBytes.Hash(_bytes);
        }

        public byte[] GetBytes() => (byte[])_bytes.Clone();
        public FlowSuiteCheckpointV2 Decode() => new FlowV2PersistenceCodec().DeserializeSuiteCheckpointUtf8(_bytes);
        public FlowSuiteCheckpointV2 Decode(string projectRoot, Action guard)
        {
            guard(); var result = IsJournal ? FlowExecutionJournal.Read(System.Text.Encoding.UTF8.GetString(_bytes), guard) : Decode();
            FlowCheckpointEvidenceStore.Hydrate(result, projectRoot, guard); return result;
        }
        internal bool Matches(FlowCheckpointFileSnapshot snapshot) => snapshot.HasBytes(_bytes, Sha256);
    }

    /// <summary>One bounded physical file observation. Missing is explicit; no restore authority is implied.
    /// GetBytes and Decode can allocate large buffers and must also be called on the caller's worker.</summary>
    public sealed class FlowCheckpointFileSnapshot
    {
        private readonly byte[] _bytes;
        public bool IsJournal { get; }
        public string StorePath { get; }
        public bool Exists => _bytes != null;
        public int ByteCount => _bytes?.Length ?? 0;
        private string _sha256;
        public string Sha256 => _bytes == null ? null : _sha256 ??= FlowCheckpointFileBytes.Hash(_bytes);

        internal FlowCheckpointFileSnapshot(string storePath, byte[] bytes)
        {
            StorePath = storePath ?? throw new ArgumentNullException(nameof(storePath));
            _bytes = bytes == null ? null : (byte[])bytes.Clone();
            IsJournal = _bytes != null && FlowExecutionJournal.IsPointer(System.Text.Encoding.UTF8.GetString(_bytes));
        }

        public byte[] GetBytes() => _bytes == null ? null : (byte[])_bytes.Clone();
        public FlowSuiteCheckpointV2 Decode()
        {
            if (!Exists) throw new InvalidOperationException("FLOW_CHECKPOINT_FILE_MISSING");
            return new FlowV2PersistenceCodec().DeserializeSuiteCheckpointUtf8(_bytes);
        }
        public FlowSuiteCheckpointV2 Decode(string projectRoot, Action guard)
        {
            guard(); var result = IsJournal ? FlowExecutionJournal.Read(System.Text.Encoding.UTF8.GetString(_bytes), guard) : Decode();
            FlowCheckpointEvidenceStore.Hydrate(result, projectRoot, guard); return result;
        }

        internal bool Matches(FlowCheckpointFileSnapshot other)
        {
            if (Exists != other.Exists) return false;
            return !Exists || HasBytes(other._bytes, other.Sha256);
        }

        internal bool HasBytes(byte[] bytes, string sha256) => Exists && bytes != null
            && ByteCount == bytes.Length && string.Equals(Sha256, sha256, StringComparison.Ordinal)
            && FlowCheckpointFileBytes.Equal(_bytes, bytes);
    }

    /// <summary>Write-local facts. An attempted replacement may have committed even when its call throws.</summary>
    public sealed class FlowCheckpointFileWriteException : IOException
    {
        public string StorePath { get; }
        public string TemporaryPath { get; }
        public string CommitId { get; }
        public string ExpectedSha256 { get; }
        public int ExpectedByteCount { get; }
        public bool ReplacementAttempted { get; }
        public bool ReplacementReturned { get; }

        internal FlowCheckpointFileWriteException(string storePath, string temporaryPath,
            FlowPreparedCheckpoint prepared, bool replacementAttempted, bool replacementReturned, Exception original)
            : base("FLOW_CHECKPOINT_FILE_WRITE_UNVERIFIED", original)
        {
            StorePath = storePath;
            TemporaryPath = temporaryPath;
            CommitId = prepared?.CommitId;
            ExpectedSha256 = prepared?.Sha256;
            ExpectedByteCount = prepared?.ByteCount ?? 0;
            ReplacementAttempted = replacementAttempted;
            ReplacementReturned = replacementReturned;
        }
    }

    internal static class FlowCheckpointFileBytes
    {
        internal static string Hash(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                var digest = sha.ComputeHash(bytes);
                const string digits = "0123456789abcdef";
                var characters = new char[digest.Length * 2];
                for (int i = 0; i < digest.Length; i++)
                {
                    characters[i * 2] = digits[digest[i] >> 4];
                    characters[i * 2 + 1] = digits[digest[i] & 15];
                }
                return new string(characters);
            }
        }

        internal static bool Equal(byte[] left, byte[] right)
        {
            if (left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }
}
