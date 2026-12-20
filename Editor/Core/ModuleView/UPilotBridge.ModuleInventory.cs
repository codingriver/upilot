// SPDX-License-Identifier: MIT
using System;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public sealed partial class UPilotBridge
    {
        [Serializable]
        private sealed class ModuleInventoryRequest
        {
            public int version = ModuleToolInventory.Version, offset;
            public string revision;
        }

        [Serializable]
        private sealed class ModuleInventoryResponse
        {
            public ModuleInventoryPage payload;
        }

        private sealed class PendingModuleInventory
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly ConnectionOrigin Origin;
            internal readonly TaskCompletionSource<ModuleInventoryPage> Completion =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            internal PendingModuleInventory(ConnectionOrigin origin) { Origin = origin; }
        }

        private PendingModuleInventory _pendingModuleInventory;

        internal (long connectionEpoch, int protocol) ReadModuleViewConnection()
        {
            lock (ConnectionStateLock)
            {
                if (!IsStateSynchronized) return (0, 0);
                return (_helloConnectionEpoch, _identityHello?.Ack?.payload?.moduleViewProtocolVersion ?? 0);
            }
        }

        internal async Task<ModuleToolInventory> ReadModuleInventoryAsync(long epoch, ModuleToolInventory previous,
            CancellationToken token)
        {
            var origin = CaptureOrigin(token);
            string project;
            lock (ConnectionStateLock)
            {
                if (origin.Epoch != epoch || !IsOriginCurrentLocked(origin, true) ||
                    _identityHello?.Ack?.payload?.moduleViewProtocolVersion != ModuleToolInventory.Version)
                    throw new InvalidOperationException("能力视图连接已变化。");
                project = _bootstrapReceipt?.ProjectPath;
            }

            var read = new ModuleInventoryRead();
            do
            {
                var revision = read.Offset == 0 ? previous?.Revision ?? "" : read.Revision;
                var page = await ReadModuleInventoryPageAsync(origin, read.Offset, revision).ConfigureAwait(false);
                if (!IsOriginCurrent(origin) ||
                    !string.Equals(page?.serverLifecycleId, origin.ServerLifetime, StringComparison.Ordinal) ||
                    !SameModuleInventoryProject(page?.projectPath, project))
                    throw new InvalidOperationException("工具清单与当前项目或服务会话不匹配。");
                var result = read.Accept(page, previous);
                if (result != null) return result;
            } while (true);
        }

        internal static bool SameModuleInventoryProject(string first, string second)
        {
            if (string.IsNullOrWhiteSpace(first) || string.IsNullOrWhiteSpace(second)) return false;
            var comparison = System.IO.Path.DirectorySeparatorChar == '\\'
                ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            return string.Equals(first.Replace('\\', '/').TrimEnd('/'), second.Replace('\\', '/').TrimEnd('/'), comparison);
        }

        private async Task<ModuleInventoryPage> ReadModuleInventoryPageAsync(ConnectionOrigin origin, int offset, string revision)
        {
            var pending = new PendingModuleInventory(origin);
            lock (ConnectionStateLock)
            {
                origin.Token.ThrowIfCancellationRequested();
                if (_pendingModuleInventory != null || !IsOriginCurrentLocked(origin, true))
                    throw new InvalidOperationException("当前连接无法读取工具清单。");
                _pendingModuleInventory = pending;
            }
            try
            {
                using var registration = origin.Token.Register(() => pending.Completion.TrySetCanceled());
                var request = new EventMessage<ModuleInventoryRequest> {
                    id = pending.Id, name = "module_view.get", sessionId = origin.SessionId,
                    timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    payload = new ModuleInventoryRequest { revision = revision, offset = offset },
                };
                if (!await SendOriginJsonAsync(JsonUtility.ToJson(request), origin.Token, origin, true).ConfigureAwait(false))
                    throw new InvalidOperationException("工具清单请求未发送。");
                return await pending.Completion.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (ConnectionStateLock)
                    if (ReferenceEquals(_pendingModuleInventory, pending)) _pendingModuleInventory = null;
            }
        }

        private bool TryReceiveModuleInventory(string json, BridgeEnvelope envelope, ClientWebSocket socket, long epoch)
        {
            if (envelope.name != "module_view.snapshot") return false;
            lock (ConnectionStateLock)
            {
                var pending = _pendingModuleInventory;
                if (pending == null || envelope.type != "event" || envelope.id != pending.Id ||
                    pending.Origin.Socket != socket || pending.Origin.Epoch != epoch ||
                    !IsOriginCurrentLocked(pending.Origin, true)) return true;
                try
                {
                    if (Encoding.UTF8.GetByteCount(json) > ModuleToolInventory.MaxPageBytes)
                        throw new InvalidOperationException("工具清单分页超过大小上限。");
                    pending.Completion.TrySetResult(JsonUtility.FromJson<ModuleInventoryResponse>(json)?.payload);
                }
                catch (Exception error) { pending.Completion.TrySetException(error); }
            }
            return true;
        }
    }
}
