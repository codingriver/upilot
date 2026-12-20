// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot
{
    // Stateless policy labels for execution consumers. This class never writes Unity state.
    internal static class UPilotEditorAdmission
    {
        internal static string BlockReason(UStatus status) => UStatusService.Activity(status) switch
        {
            "idle" => "",
            "compiling" => "CompilationInProgress",
            "reload_pending" => "DomainReloadPending",
            "deferred" => "CompileDeferred",
            "failed" => "CompileErrors",
            _ => "Unity" + status,
        };
    }
}
