using System;
using System.IO;
using System.Text;

namespace CodingRiver.UPilot.Flow.Core
{
    public sealed partial class FlowStepExecutor
    {
        // Runs inside the existing history worker and its original deadline; never adopts execution state.
        private FlowStepSuiteRun ReadSuiteHistoryByFormat(string id, string operationId, long deadline, Func<long> clock, out FlowFixtureSnapshot fixtures, LifetimeStorageInputs lifetime = null)
        {
            fixtures = null;
            void Guard()
            {
                if (clock() >= deadline) throw new TimeoutException("The original historical read observation deadline expired.");
            }
            Guard();
            if (lifetime != null) return ReadLifetimeSuiteHistory(id, operationId, lifetime, Guard, out fixtures);
            string path = Path.Combine(_suiteStoragePath + ".history", id + ".json");
            var snapshot = new FlowCheckpointFileStore(path).Read(Guard);
            if (!snapshot.Exists) throw new FileNotFoundException("SUITE_HISTORY_NOT_FOUND");
            var root = FlowJsonCodec.ParseObject(new UTF8Encoding(false, true).GetString(snapshot.GetBytes()));
            var version = FlowJsonSchema.Property(root, "storageFormatVersion");
            if (version?.Value != "2" && version?.Value != "3" && version?.Value != "4" && version?.Value != "5") throw new InvalidDataException("SUITE_HISTORY_FORMAT_UNSUPPORTED");
            var parent = snapshot.Decode(_evidenceProjectRoot, Guard);
            var suite = parent.suite;
            if (suite == null || !suite.terminal || suite.suiteRunId != id || suite.operationId != operationId)
                throw new InvalidDataException("SUITE_IDENTITY_MISMATCH");
            Guard(); fixtures = ProjectFixtureSnapshot(parent); return suite;
        }
    }
}
