using System;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Explicit business messages. Only subscribers decide where the message is sent.</summary>
    public static class FlowStepMessages
    {
        public static event Action<string, string, string> Published;

        public static void Publish(string runId, string instanceId, string message)
        {
            var subscribers = Published;
            if (subscribers == null) return;
            foreach (Action<string, string, string> subscriber in subscribers.GetInvocationList())
            {
                try { subscriber(runId, instanceId, message); }
                catch (Exception error)
                {
                    FlowStepDiagnostics.Capture(instanceId).Exception(error, "Flow Step message subscriber failed, runId=" + runId);
                }
            }
        }
    }
}
