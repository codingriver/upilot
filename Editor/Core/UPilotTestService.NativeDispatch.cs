using System;
using System.Reflection;

namespace CodingRiver.UPilot
{
    public partial class UPilotTestService
    {
        // Execution-local receipt within this service's existing durable admission. It is
        // never a runner, lifecycle state, retry authority or replacement official GUID.
        private string _officialExecuteAdmissionId;
        private string _officialCancelRunGuid;

        private sealed class TestNativeAdmissionPreflightException : InvalidOperationException
        {
            internal TestNativeAdmissionPreflightException(Exception cause)
                : base("Native runner admission refused before creating a new run: " + cause.Message, cause) { }
        }

        internal static string ObserveNativeRunnerOccupancy()
        {
            var apiType = FindType("UnityEditor.TestTools.TestRunner.Api.TestRunnerApi");
            return apiType == null ? "inactive" : UPilotTestRunnerAdapter.Get(apiType).ProbeAdmissionOccupancy(out _);
        }

        internal static void RequireNativeRunnerAdmission(Type apiType)
        {
            UPilotEditorExtensions.RequireNoBlockingWork("test.run");
            string occupancy = UPilotTestRunnerAdapter.Get(apiType).ProbeAdmissionOccupancy(out string diagnostic);
            if (occupancy == "active")
                throw new InvalidOperationException("TEST_NATIVE_RECURSION_OR_OCCUPANCY: A native UTF job is already active.");
            if (occupancy != "inactive")
                throw new InvalidOperationException("TEST_NATIVE_OCCUPANCY_UNVERIFIED: " + diagnostic);
        }

        // Shared sole official cancellation dispatch. Persist the original intent first.
        internal bool InvokeOfficialCancelOnce(MethodInfo method, string officialGuid, Action checkOriginalOwner)
        {
            if (method == null || checkOriginalOwner == null || !method.IsStatic
                || method.ReturnType != typeof(bool) || method.GetParameters().Length != 1
                || method.GetParameters()[0].ParameterType != typeof(string))
                throw new ArgumentException("TEST_OFFICIAL_CANCEL_BINDING_INVALID");
            checkOriginalOwner();
            if (!Guid.TryParse(officialGuid, out _) || _activeRunGuid != officialGuid
                || _lastResults?.runGuid != officialGuid || !_isRunning
                || !_lastResults.cancelRequested || _lastResults.cancelAttemptCount != 1)
                throw new InvalidOperationException("TEST_ORIGINAL_CANCEL_INTENT_REQUIRED");
            if (_officialCancelRunGuid == officialGuid)
                throw new InvalidOperationException("TEST_OFFICIAL_CANCEL_ALREADY_DISPATCHED");
            checkOriginalOwner(); _officialCancelRunGuid = officialGuid;
            return (bool)method.Invoke(null, new object[] { officialGuid });
        }

        // Shared by the existing native facade and the future Flow phased resource port.
        // The caller owns the actual admission Task, strict pre-start persistence and the
        // original guard/deadline. No timeout wrapper may replay this method.
        internal string ExecuteOfficialRunOnce(object api, MethodInfo executeMethod, object settings,
            TestRunResultPayload admission, Action checkOriginalOwner)
        {
            if (api == null || executeMethod == null || settings == null || admission == null
                || checkOriginalOwner == null || executeMethod.ReturnType != typeof(string)
                || executeMethod.IsStatic || executeMethod.GetParameters().Length != 1)
                throw new ArgumentException("TEST_OFFICIAL_EXECUTE_BINDING_INVALID");
            checkOriginalOwner();
            if (!ReferenceEquals(_lastResults, admission) || !_isRunning
                || string.IsNullOrEmpty(admission.runAdmissionId) || admission.runGuid != admission.runAdmissionId
                || !admission.runnerStartAttempted || !string.IsNullOrEmpty(_activeRunGuid))
                throw new InvalidOperationException("TEST_ORIGINAL_ADMISSION_REQUIRED");
            if (_officialExecuteAdmissionId == admission.runAdmissionId)
                throw new InvalidOperationException("TEST_OFFICIAL_EXECUTE_ALREADY_DISPATCHED");
            RequireNativeRunnerAdmission(api.GetType());
            checkOriginalOwner();
            // The durable runnerStartAttempted intent has already committed. Claim before
            // invoking the single official Execute, including throws and missing GUIDs.
            _officialExecuteAdmissionId = admission.runAdmissionId;
            var returned = executeMethod.Invoke(api, new[] { settings });
            if (!(returned is string officialGuid) || !Guid.TryParse(officialGuid, out _)
                || officialGuid == admission.runAdmissionId)
                throw new InvalidOperationException("TEST_OFFICIAL_RUN_GUID_UNVERIFIED: Execute may have scheduled work; do not replay.");
            return officialGuid; // Only the actual official Execute return value is adopted.
        }
    }
}
