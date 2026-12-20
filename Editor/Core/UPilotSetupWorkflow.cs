// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodingRiver.UPilot
{
    internal sealed class UPilotSetupWorkflow
    {
        internal enum Step { Ports, Environment, Agents, Start }
        // Invoked on the Editor thread. A replacement window must not overlap a closing window's task.
        internal static bool IsRunning { get; private set; }
        private CancellationTokenSource _cancel;
        internal Step Current { get; private set; }
        internal bool CanCancel => (Current == Step.Ports || Current == Step.Environment) && _cancel?.IsCancellationRequested == false;
        internal int WsPort { get; private set; }
        internal int HttpPort { get; private set; }
        internal string Host { get; }
        internal string[] Clients { get; }
        internal AgentMcpConfigStatus[] Registrations { get; private set; }
        internal string Interpreter { get; }
        private readonly bool _automaticPorts, _makeDefault, _approveWrites, _keepStandalone;
        private readonly bool _hasPorts;
        internal bool PortsCommitted { get; private set; }

        internal UPilotSetupWorkflow(string host, int ws, int http, bool automaticPorts, bool hasPorts,
            string interpreter, bool makeDefault, bool keepStandalone, bool approveWrites)
        {
            Host = host?.Trim();
            WsPort = ws;
            HttpPort = http;
            _automaticPorts = automaticPorts;
            _hasPorts = hasPorts;
            Interpreter = interpreter?.Trim(); // null selects automatic preparation, empty manual input is invalid.
            _makeDefault = makeDefault;
            _keepStandalone = keepStandalone;
            Clients = UPilotAgentSetup.DefaultSetupClients();
            _approveWrites = approveWrites;
        }

        internal void Cancel()
        {
            if (CanCancel) _cancel.Cancel();
        }

        internal static bool SetupPortAvailable(int port)
        {
            if (UPilotPortAllocator.IsPortAvailable(port)) return true;
            var manager = UPilotMcpServerManager.Instance;
            var status = manager.GetStatus();
            return status.ProcessOwnership == McpProcessOwnership.CurrentUPilot &&
                ((port == manager.WsPort && status.WsPortListening) ||
                 (port == manager.HttpPort && status.HttpPortListening));
        }

        internal static (int ws, int http) SelectPorts(string host, int ws, int http, bool automatic,
            bool fresh, Func<int, bool> available, UPilotPortRegistry registry, string project)
        {
            if (string.IsNullOrWhiteSpace(host) || Uri.CheckHostName(host.Trim()) == UriHostNameType.Unknown)
                throw new InvalidDataException("请填写有效的 Host。");
            if (!automatic || !fresh)
            {
                UPilotPortRegistry.ValidatePorts(ws, http);
                var keepWs = available(ws);
                var keepHttp = available(http);
                if (keepWs && keepHttp) return (ws, http);
                if (!automatic) throw new IOException($"指定端口不可用，请检查 WS {ws} 和 HTTP {http}。");
                if (keepWs) return (ws, registry.RecommendReplacement(UPilotBridge.DefaultHttpPort, ws, 100));
                if (keepHttp) return (registry.RecommendReplacement(UPilotBridge.DefaultWsPort, http, 100), http);
            }
            var pair = registry.Recommend(project, UPilotBridge.DefaultWsPort, UPilotBridge.DefaultHttpPort, 100);
            registry.ValidateRecommendation(pair.wsPort, pair.httpPort);
            return pair;
        }

        private void SavePorts(bool first)
        {
            var project = UPilotProjectConfig.ProjectRoot;
            var pair = SelectPorts(Host, WsPort, HttpPort, _automaticPorts, first && !_hasPorts,
                SetupPortAvailable, UPilotPortRegistry.ForUser(), project);
            var config = UPilotProjectConfig.Current;
            var changed = config.mcp == null || pair.ws != config.mcp.wsPort || pair.http != config.mcp.httpPort ||
                config.mcp.wsHost != Host;
            if (!first)
            {
                if (config.mcp == null || config.mcp.wsHost != Host || config.mcp.wsPort != WsPort || config.mcp.httpPort != HttpPort)
                    throw new IOException("环境准备期间项目端口已被修改，请重新检查配置。");
                if (!changed) return;
            }
            var manager = UPilotMcpServerManager.Instance;
            if (changed && (manager.LifecycleSnapshot.IsReady ||
                manager.GetStatus().ProcessOwnership == McpProcessOwnership.CurrentUPilot))
                throw new InvalidOperationException("请先停止当前项目的服务，再修改网络地址。");
            WsPort = pair.ws;
            HttpPort = pair.http;
            config.mcp ??= new UPilotMcpConfig();
            config.mcp.wsHost = Host;
            config.mcp.wsPort = WsPort;
            config.mcp.httpPort = HttpPort;
            // Initial serialization includes safety defaults. Never grant a read-only draft even temporarily.
            UPilotProjectConfig.Save(config, updateEndpoints: true, expectedRuntime: null,
                writeAccess: first && !_hasPorts ? _approveWrites : (bool?)null);
            UPilotBridge.Instance.ApplyProjectEndpoints(Host, WsPort, HttpPort);
            PortsCommitted = true;
        }

        internal Task RunAsync(bool requestStart, Action<string, string> onStartAccepted = null) =>
            RunExclusiveAsync(token => ConfigureAsync(requestStart, token, onStartAccepted));

        internal async Task RunExclusiveAsync(Func<CancellationToken, Task> configure)
        {
            if (IsRunning) throw new InvalidOperationException("已有配置任务正在执行。");
            IsRunning = true;
            using var cancellation = _cancel = new CancellationTokenSource();
            try { await configure(cancellation.Token); }
            finally
            {
                _cancel = null;
                IsRunning = false;
            }
        }

        private async Task ConfigureAsync(bool requestStart, CancellationToken token, Action<string, string> onStartAccepted)
        {
            var manager = UPilotMcpServerManager.Instance;
            var runtime = UPilotServerRuntimeService.Instance;
            void Guard()
            {
                token.ThrowIfCancellationRequested();
                if (manager.LifecycleSnapshot.Operation?.Active == true || UPilotUpdateService.Instance.IsServiceStartBlocked ||
                    UPilotServiceMaintenance.IsActive)
                    throw new InvalidOperationException("已有服务操作或更新正在进行，请等待原操作结束。");
            }

            Guard();
            if (Interpreter != null && (!Path.IsPathFullyQualified(Interpreter) || !File.Exists(Interpreter)))
            {
                Current = Step.Environment;
                throw new InvalidDataException("请选择有效的 Python 解释器绝对路径或切换到自动配置。");
            }
            SavePorts(true);
            Current = Step.Environment;
            if (!_keepStandalone)
                await runtime.ApplyRuntimeSelectionAsync(UPilotServerRuntimeMode.Python, Interpreter,
                    cancellationToken: token, makeDefault: Interpreter != null && _makeDefault, validateBeforeSave: Guard, inlineErrors: true);
            Guard();
            Current = Step.Ports;
            SavePorts(false);

            Current = Step.Agents;
            if (_hasPorts) UPilotProjectConfig.SetProjectWriteAccess(_approveWrites);
            UPilotAgentSetup.SetEnabledAgentClients(Clients);
            var selection = UPilotSetupState.CaptureSelection(Clients, _approveWrites);
            if (selection.WsHost != Host || selection.WsPort != WsPort || selection.HttpPort != HttpPort)
                throw new IOException("项目地址已变化，请重新检查配置。");
            await Task.Run(() => UPilotAgentSetup.SyncSetupRules(selection));
            Guard();
            Registrations = UPilotAgentSetup.SyncSetupClients(selection);
            await UPilotSetupState.VerifyAndMarkCompletedAsync(selection);
            UPilotAgentSetup.MarkAgentRulesHandledForCurrentProject();

            Current = Step.Start;
            Guard();
            if (requestStart && !manager.LifecycleSnapshot.IsReady)
                await UPilotQuickStart.StartConfiguredServiceAsync(onStartAccepted);
            if (!manager.LifecycleSnapshot.IsReady)
                throw new InvalidOperationException("服务尚未就绪，请查看当前服务状态。");
        }
    }
}
