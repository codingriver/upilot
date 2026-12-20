using System;
namespace CodingRiver.UPilot.Flow {
    [Serializable] internal sealed class FlowStepReleaseProof {
        public bool eligible;
        public string runId, operationId, stateHash, reason;
        public string adapter = "builtin-wait-v1";
    }
}
