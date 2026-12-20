// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using CodingRiver.UPilot.Lifecycle;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotMcpServerManager
    {
        // A detached token for a file-preparation task, never a service state or a durable lease.
        // Domain Reload discards it; an admitted request is instead observed through its receipt.
        internal sealed class PreparedServiceContext
        {
            private readonly UPilotMcpServerManager _owner;
            internal string Scope { get; }
            internal int HttpPort { get; }
            internal int WsPort { get; }
            internal string OperationId { get; }
            internal long Generation { get; }
            internal string ServiceLifetime { get; }
            internal string EditorSessionId { get; }

            internal PreparedServiceContext(UPilotMcpServerManager owner, LifecycleSnapshot snapshot, int httpPort, int wsPort)
            {
                _owner = owner;
                Scope = snapshot.Scope;
                HttpPort = httpPort;
                WsPort = wsPort;
                OperationId = snapshot.Operation?.Id ?? "";
                Generation = snapshot.Generation;
                ServiceLifetime = snapshot.ServiceLifetime;
                EditorSessionId = snapshot.EditorSessionId;
            }

            internal bool BelongsTo(UPilotMcpServerManager manager) => ReferenceEquals(_owner, manager);
        }

        internal PreparedServiceContext CapturePreparedServiceContext()
        {
            EnsureInitialServiceRecovery();
            // Capture cached project configuration before taking the short ingress lock.
            var httpPort = HttpPort;
            var wsPort = WsPort;
            lock (_lifecycleIngress)
            {
                var snapshot = _machine.Snapshot();
                var context = new PreparedServiceContext(this, snapshot, httpPort, wsPort);
                var reason = PreparedServiceContextProblem(context, snapshot, httpPort, wsPort);
                if (reason.Length != 0) throw new InvalidOperationException(reason);
                return context;
            }
        }

        internal void ValidatePreparedServiceContext(PreparedServiceContext context)
        {
            // This observation does not initialize/recover the Manager or tick a deadline.
            var httpPort = HttpPort;
            var wsPort = WsPort;
            lock (_lifecycleIngress)
            {
                var reason = PreparedServiceContextProblem(context, _machine?.Snapshot(), httpPort, wsPort);
                if (reason.Length != 0) throw new InvalidOperationException(reason);
            }
        }

        internal LifecycleRequestReceipt FindServiceRequest(string requestId)
        {
            if (string.IsNullOrWhiteSpace(requestId)) return null;
            var snapshot = _machine?.Snapshot();
            var receipt = snapshot?.Requests.FirstOrDefault(item => item.Request?.RequestId == requestId);
            if (receipt != null) return receipt;
            // The continuation keeps the Update owner; it is not a second Start operation.
            var operation = snapshot?.Operation;
            return operation?.Kind == LifecycleOperationKind.Update && operation.UpdateApplicationVerified &&
                operation.UpdateStartRequestId == requestId ? new LifecycleRequestReceipt {
                    Request = new LifecycleRequest { RequestId = requestId, Kind = LifecycleOperationKind.Update,
                        Origin = LifecycleOrigin.PackageUpdate, Scope = operation.Scope, Update = operation.Update,
                        TimeoutMs = operation.DeadlineMs - operation.StartedAtMs },
                    OperationId = operation.Id, DeadlineMs = operation.DeadlineMs, Outcome = operation.Outcome, Reason = operation.Reason
                } : null;
        }

        private string PreparedServiceContextProblem(PreparedServiceContext context, LifecycleSnapshot snapshot,
            int httpPort, int wsPort)
        {
            if (context == null || !context.BelongsTo(this))
                return "配套 Server 准备的原服务上下文缺失或不属于当前 Manager；未提交重启。";
            if (_preserveInvalidRecord || snapshot == null || snapshot.State == LifecycleState.Restoring)
                return "服务记录尚未可信恢复；未启用准备结果或提交重启。";
            if (snapshot.Operation?.Active == true)
                return "已有服务操作正在执行；原文件准备不得抢占该操作。";
            if (snapshot.Scope != CurrentProjectRoot || context.Scope != snapshot.Scope ||
                context.HttpPort != httpPort || context.WsPort != wsPort ||
                httpPort <= 0 || httpPort > 65535 || wsPort <= 0 || wsPort > 65535 || httpPort == wsPort ||
                context.OperationId != (snapshot.Operation?.Id ?? "") || context.Generation != snapshot.Generation ||
                context.ServiceLifetime != snapshot.ServiceLifetime || context.EditorSessionId != snapshot.EditorSessionId)
                return "项目、端口或服务操作身份已变化；原文件准备结果未用于新的重启。";
            return "";
        }
    }
}
