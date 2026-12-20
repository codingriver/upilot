using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CodingRiver.UPilot.Flow
{
















    public static class FlowLogPolicyApi
    {
        public static FlowLogPolicyResult Evaluate(System.Collections.Generic.IEnumerable<ConsoleCaptureRecord> records,
            System.Collections.Generic.IEnumerable<FlowLogInterval> intervals, System.Collections.Generic.IEnumerable<FlowLogRule> rules,
            FlowLogEvidence evidence = null) => FlowServiceBinding.ReportServices.EvaluateLogPolicy(
                records?.Where(item => item != null).Select(FlowConsoleRecordAdapter.FromCapture), intervals, rules, evidence, Logger.ServiceObservationSource);
        public static string Fingerprint(ConsoleCaptureRecord record) =>
            FlowServiceBinding.ReportServices.LogFingerprint(FlowConsoleRecordAdapter.FromCapture(record));
    }
}
