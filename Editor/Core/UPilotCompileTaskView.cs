// SPDX-License-Identifier: MIT
namespace CodingRiver.UPilot
{
    internal sealed class UPilotCompileTaskView
    {
        internal readonly string OperationId, Phase, Summary, EvidenceNotice;
        internal readonly bool HasOperation, HasFailure;
        internal UPilotCompileTaskView(UPilotCompileCommittedObservation value)
        {
            OperationId = value?.CompileOperationId ?? "";
            HasOperation = !string.IsNullOrEmpty(OperationId);
            Phase = value?.Phase ?? "";
            HasFailure = HasOperation && (Phase == "failed" || !string.IsNullOrEmpty(value.VerificationFailure));
            Summary = !HasOperation ? "无" : HasFailure ? "编译任务失败" : Phase switch {
                "queued" => "等待执行", "compiling" => "正在执行", "compiler_finished" => "编译结束，等待结果确认",
                "domain_reload" => "等待关联域重载", "verifying" => "正在验证结果", "completed" => "结果已验证通过",
                _ => "任务结果待确认",
            };

            var reason = value?.EvidenceUnavailableReason ?? "";
            var verificationFailure = value?.VerificationFailure ?? "";
            var unavailable = Phase == "unknown" && (HasOperation ||
                (!string.IsNullOrEmpty(reason) && reason != "compile_not_observed"));
            EvidenceNotice = "";
            if (unavailable || !string.IsNullOrEmpty(verificationFailure))
            {
                var message = verificationFailure switch {
                    "queued_persistence_failed" => "编译请求记录保存失败，未触发编译。",
                    "compile_evidence_persist_failed" => "编译证据保存或回读失败。",
                    "compile_evidence_verification_failed" => "编译结果与持久化证据不匹配，无法确认结果。",
                    _ => value?.EvidenceUnavailableMessage,
                };
                EvidenceNotice = "当前编译记录无法验证：" +
                    (string.IsNullOrWhiteSpace(message) ? "尚未获得可验证的编译结果。" : message) +
                    "\n请查看编译诊断；Unity 当前状态以 UStatus 为准。";
            }
        }
    }
}
