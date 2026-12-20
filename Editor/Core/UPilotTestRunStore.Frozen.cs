using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using UnityEngine;

namespace CodingRiver.UPilot
{
    internal static partial class UPilotTestRunStore
    {
        // The Unity serializer runs only at the caller's main-thread freeze boundary. All
        // ownership checks, locking, sequencing, hashing and IO below consume immutable BCL data.
        internal static FrozenSnapshot Freeze(TestRunResultPayload snapshot)
        {
            if (snapshot == null) throw new ArgumentNullException(nameof(snapshot));
            return FrozenSnapshot.Parse(JsonUtility.ToJson(snapshot.ShallowCopyForPersistence(), true));
        }
        internal sealed class FrozenSnapshot
        {
            private readonly string _json;
            internal readonly string RunGuid, RunAdmissionId, ServiceLifecycleId;
            internal readonly long SnapshotSequence, EndedAt;
            internal readonly bool Released;
            internal bool IsAdmission => !string.IsNullOrEmpty(RunAdmissionId) && RunGuid == RunAdmissionId;
            private FrozenSnapshot(string json, XElement root)
            {
                _json = json;
                RunGuid = Text(root, "runGuid"); RunAdmissionId = Text(root, "runAdmissionId");
                ServiceLifecycleId = Text(root, "serviceLifecycleId");
                SnapshotSequence = Number(root, "snapshotSequence"); EndedAt = Number(root, "endedAt");
                Released = Field(root, "terminal")?.Value == "true" && Field(root, "cleanupSucceeded")?.Value == "true"
                    && Field(root, "cleanupPending")?.Value == "false" && Text(root, "cleanupStatus") == "completed"
                    && !(Field(root, "unresolvedResources")?.Elements().Any() ?? true);
            }
            internal static FrozenSnapshot Parse(string json)
            {
                using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
                var root = XElement.Load(reader);
                if ((string)root.Attribute("type") != "object") throw new InvalidDataException("TestRuns snapshot must be an object.");
                return new FrozenSnapshot(json, root);
            }
            private static XElement Field(XElement root, string name)
            {
                var fields = root.Elements(name).ToArray();
                if (fields.Length > 1) throw new InvalidDataException("Duplicate TestRuns ownership field: " + name);
                return fields.SingleOrDefault();
            }
            private static string Text(XElement root, string name)
            {
                var field = Field(root, name);
                if (field == null || (string)field.Attribute("type") == "null") return "";
                if ((string)field.Attribute("type") != "string") throw new InvalidDataException("Invalid TestRuns identity type: " + name);
                return field.Value;
            }
            private static long Number(XElement root, string name)
            {
                var field = Field(root, name);
                if (field == null) return 0;
                if ((string)field.Attribute("type") != "number"
                    || !long.TryParse(field.Value, NumberStyles.None, CultureInfo.InvariantCulture, out long value))
                    throw new InvalidDataException("Invalid TestRuns sequence/time: " + name);
                return value;
            }
            internal string WithSequence(long sequence)
            {
                using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(_json), XmlDictionaryReaderQuotas.Max);
                var root = XElement.Load(reader);
                var sequenceField = Field(root, "snapshotSequence");
                var errorField = Field(root, "persistenceError");
                if (sequenceField == null) root.Add(new XElement("snapshotSequence", new XAttribute("type", "number"), sequence));
                else { sequenceField.SetAttributeValue("type", "number"); sequenceField.Value = sequence.ToString(CultureInfo.InvariantCulture); }
                if (errorField == null) root.Add(new XElement("persistenceError", new XAttribute("type", "string"), ""));
                else { errorField.SetAttributeValue("type", "string"); errorField.Value = ""; }
                using var output = new MemoryStream();
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(output, Encoding.UTF8, false, true))
                { root.WriteTo(writer); writer.Flush(); }
                return Encoding.UTF8.GetString(output.ToArray());
            }
        }
        internal sealed class FrozenCommitException : IOException
        {
            // A snapshot may have committed before a pointer failed. This evidence prevents
            // sequence rollback; it does not prove pointer ownership or authorize replay.
            internal readonly long WrittenSequence;
            internal FrozenCommitException(Exception cause, long sequence)
                : base("Frozen TestRuns commit failed: " + cause.Message, cause) { WrittenSequence = sequence; }
        }
        private static FrozenSnapshot ReadOwnerIdentity(string path) => File.Exists(path)
            ? FrozenSnapshot.Parse(ReadSharedText(path)) : null;

        // Worker-only. The guard reads a captured thread-safe owner projection and the one
        // original deadline. The owning caller retains the actual Task until it terminates.
        internal static long SaveFrozen(string directory, FrozenSnapshot snapshot, bool active, bool clearActive,
            Action checkOriginalOwner, bool admitting = false)
        {
            if (snapshot == null || checkOriginalOwner == null) throw new ArgumentNullException();
            long written = 0;
            try
            {
                WithLock(directory, () => {
                    checkOriginalOwner();
                    if (admitting)
                    {
                        ValidateLifecycle(snapshot.ServiceLifecycleId);
                        if (!snapshot.IsAdmission || !snapshot.RunGuid.StartsWith("admission-", StringComparison.Ordinal)
                            || !Guid.TryParseExact(snapshot.RunGuid.Substring("admission-".Length), "N", out _))
                            throw new ArgumentException("A distinct TestRuns admission identity is required.");
                        RetirePreviousLifetimeLocked(directory, snapshot.ServiceLifecycleId, checkOriginalOwner);
                        checkOriginalOwner();
                        if (File.Exists(Path.Combine(directory, UPilotOutputPaths.Files.ActiveRun)))
                            throw new IOException("A TestRuns owner in the current service lifetime already exists; runner start refused.");
                    }
                    SaveFrozenLocked(directory, snapshot, active, clearActive, admitting,
                        checkOriginalOwner, sequence => written = sequence);
                }, checkOriginalOwner);
                return written;
            }
            catch (Exception error) { throw new FrozenCommitException(error, written); }
        }
        private static void SaveFrozenLocked(string directory, FrozenSnapshot snapshot, bool active,
            bool clearActive, bool admitting, Action checkOriginalOwner, Action<long> snapshotWritten)
        {
            checkOriginalOwner(); ValidateRunGuid(snapshot.RunGuid);
            string activePath = Path.Combine(directory, UPilotOutputPaths.Files.ActiveRun);
            string owner = File.Exists(activePath) ? ReadSharedText(activePath).Trim() : null;
            if ((active || clearActive) && owner != null && owner != snapshot.RunGuid
                && !FrozenAdmissionOwns(directory, owner, snapshot))
                throw new IOException("Active TestRuns pointer belongs to another run; commit refused.");
            if (active && !clearActive && snapshot.IsAdmission && owner == null && !admitting)
                throw new IOException("The TestRuns admission is no longer active; commit refused.");
            string path = Path.Combine(directory, snapshot.RunGuid + ".json");
            SnapshotHeader previous = ReadHeader(path);
            if (previous.exists && (previous.snapshotSequence > snapshot.SnapshotSequence
                || (previous.endedAt > 0 && snapshot.EndedAt == 0)))
                throw new IOException("A newer TestRuns snapshot or terminal result already exists.");
            long sequence = checked(Math.Max(snapshot.SnapshotSequence, previous.snapshotSequence) + 1);
            string json = snapshot.WithSequence(sequence);
            checkOriginalOwner(); AtomicWrite(path, json, checkOriginalOwner);
            snapshotWritten(sequence);
            checkOriginalOwner(); WritePointerIfChanged(Path.Combine(directory, UPilotOutputPaths.Files.LastRun), snapshot.RunGuid, checkOriginalOwner);
            checkOriginalOwner();
            if (clearActive)
            {
                if (owner != null) ClearOwnedPointer(activePath, owner, checkOriginalOwner);
            }
            else if (active) WritePointerIfChanged(activePath, snapshot.RunGuid, checkOriginalOwner);
            checkOriginalOwner();
            if (clearActive && snapshot.Released && snapshot.EndedAt > 0)
            {
                // The guarded store remains recovery/dispatch history. User-facing reports
                // are separate, expirable output; a report failure cannot undo a committed result.
                string suffix = Path.DirectorySeparatorChar + UPilotOutputPaths.TestState.Replace('/', Path.DirectorySeparatorChar);
                string full = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
                if (full.EndsWith(suffix, Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    string project = full.Substring(0, full.Length - suffix.Length);
                    try
                    {
                        string report = Path.Combine(UPilotOutputPaths.Resolve(UPilotOutputPaths.TestReports, project), snapshot.RunGuid);
                        Directory.CreateDirectory(report);
                        AtomicWrite(Path.Combine(report, UPilotOutputPaths.Files.TestResult), json);
                        UPilotOutputRetention.Complete(project, "test/" + snapshot.RunGuid, snapshot.EndedAt, new[] { report });
                    }
                    catch (Exception error) { Logger.ReportFailure("OUTPUT", "Archive test report " + snapshot.RunGuid, error, scope: snapshot.RunGuid); }
                }
            }
        }
        private static bool FrozenAdmissionOwns(string directory, string owner, FrozenSnapshot snapshot)
        {
            if (string.IsNullOrEmpty(snapshot.RunAdmissionId) || owner != snapshot.RunAdmissionId) return false;
            ValidateLifecycle(snapshot.ServiceLifecycleId);
            var admission = ReadOwnerIdentity(Path.Combine(directory, owner + ".json"));
            return admission != null && admission.IsAdmission && admission.RunGuid == owner
                && admission.ServiceLifecycleId == snapshot.ServiceLifecycleId && admission.EndedAt == 0;
        }
    }
}
