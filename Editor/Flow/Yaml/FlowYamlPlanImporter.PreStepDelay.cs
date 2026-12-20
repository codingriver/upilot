using System;
using System.Collections.Generic;
using System.Globalization;

namespace CodingRiver.UPilot.Flow.Yaml
{
    public sealed partial class FlowYamlPlanImporter
    {
        private sealed partial class Lowering
        {
            private const string DelayOptionPath = "$options.preStepDelayMs";

            private int PreStepDelayMs => _options.PreStepDelayMs;

            private object WithPreStepDelay(string id, string compilerPath, string sourcePath,
                Func<string, string, object> body)
            {
                int milliseconds = PreStepDelayMs;
                if (milliseconds == 0) return body(id, compilerPath);
                object arguments;
                try
                {
                    // Reuse the existing exact registration/phase/encoding validator and duration conversion.
                    // The importer never constructs or invokes this Step.
                    arguments = BuildArguments("wait", WaitSecondsStepId, "PreStepDelayMs",
                        new Dictionary<string, string>(StringComparer.Ordinal) {
                            ["duration"] = milliseconds.ToString(CultureInfo.InvariantCulture) + "ms"
                        }, sourcePath);
                }
                catch (FlowYamlImportFailure error)
                {
                    throw new FlowYamlImportFailure(error.Code, DelayOptionPath,
                        "PreStepDelayMs requires the explicit existing phased wait Step; original validation failure is retained.", inner: error);
                }
                Note(id, compilerPath, sourcePath);
                string delayId = id + "_pre_delay";
                Note(delayId, compilerPath + ".children[0]", sourcePath);
                var delay = Map(("kind", "Action"), ("nodeId", delayId), ("stepId", WaitSecondsStepId), ("arguments", arguments),
                    // Delay starts before the original action/loop timeout. Its own explicit finite allowance
                    // and ordinary cleanup reserve are included by the sole compiler in the original Suite cap.
                    ("timeoutMs", (long)milliseconds + _options.DefaultTimeoutMs), ("cleanupTimeoutMs", _options.CleanupTimeoutMs));
                return Sequence(id, new List<object> { delay,
                    body(id + "_after_delay", compilerPath + ".children[1]") });
            }
        }
    }
}
