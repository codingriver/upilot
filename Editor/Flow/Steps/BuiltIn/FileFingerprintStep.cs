using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    [FlowStep("upilot.file_fingerprint", Subtitle = "读取单文件字节指纹",
              Description = "对指定资产或当前 Case 工作区内的已声明文件读取稳定的 SHA-256，不导入或修改文件。")]
    public sealed class FileFingerprintStep : FlowObjectStepBase, IFlowReadOnlyStep
    {
        private const long Limit = 64L * 1024 * 1024;
        private Task<FlowFileFingerprintLease> _read;
        private CancellationTokenSource _cancel;
        private string _workspace, _facts;
        protected override FlowArgumentSchema Arguments =>
            new FlowArgumentSchema()
                .String("scope", "workspace", allowed: new[] { "workspace", "asset" })
                .String("path", minLength: 1, maxLength: 200, required: true)
                .String("workspaceId")
                .Boolean("allowMissing", false);
        protected override FlowArgumentSchema Outputs =>
            new FlowArgumentSchema().Boolean("exists").Integer("size").String("sha256");
        protected override bool OwnsTransientResource => true;
        protected override string FailureCode => "FLOW_FINGERPRINT_READ_FAILED";
        protected override void ValidateArguments(FlowArgumentReader args)
        {
            var path = args.String("path");
            bool asset = args.String("scope", "workspace") == "asset";
            RequireArgument(!string.IsNullOrWhiteSpace(path) && path.Split('/').All(AllowedSegment) &&
                                (!asset || path.StartsWith("Assets/", StringComparison.Ordinal) &&
                                               !path.StartsWith("Assets/__UPilotFlowWorkspaces/",
                                                                StringComparison.OrdinalIgnoreCase)),
                            "path", "FLOW_FINGERPRINT_PATH_INVALID", "Expected a contained ordinary file.");
            RequireArgument(!asset || !args.Contains("workspaceId"), "workspaceId", "FLOW_FINGERPRINT_SCOPE_INVALID",
                            "Asset scope cannot borrow a workspace credential.");
        }
        private static bool AllowedSegment(string s) =>
            s.Length != 0 && !s.StartsWith(".", StringComparison.Ordinal) &&
            !s.EndsWith(".", StringComparison.Ordinal) && !s.EndsWith(" ", StringComparison.Ordinal) &&
            s.IndexOfAny(new[] { '\\', ':', '*', '?', '"', '<', '>', '|' }) < 0 && s.All(c => !char.IsControl(c)) &&
            !System.Text.RegularExpressions.Regex.IsMatch(
                s, @"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(\.|$)",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase |
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        private string LiveFacts(FlowCommittedPhase phase)
        {
            if (_workspace != phase.RunId + "/resource/Workspace/case")
                throw new FlowStepException("FLOW_FINGERPRINT_WORKSPACE_OWNER",
                                            "Expected this Case's workspace credential.");
            var o = ObserveResource(phase.RunId, phase.InstanceId, _workspace);
            if (o == null || !o.Terminal || !o.Verified || o.ResourceId != _workspace ||
                !string.IsNullOrEmpty(o.ErrorCode))
                throw new FlowStepException("FLOW_FINGERPRINT_WORKSPACE_NOT_LIVE", "No verified live workspace.");
            return o.FactsJson;
        }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var a = context.Arguments;
            string path = a.String("path"), root = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            bool missing = a.Boolean("allowMissing");
            string owner = null, markerFile = null;
            if (a.String("scope", "workspace") == "workspace")
            {
                _workspace = a.String("workspaceId");
                _facts = LiveFacts(phase);
                var facts = FlowAuthoringServices.ParseValue(_facts);
                var m = FlowAuthoringServices.ParseValue(facts.String("manifestJson"));
                owner = phase.RunId + ":" + _workspace;
                var marker = m.String("marker");
                if (facts.Boolean("released") || facts.String("runId") != phase.RunId ||
                    facts.String("resourceId") != _workspace || m.String("owner") != owner ||
                    !Guid.TryParseExact(marker, "N", out _))
                    throw new FlowStepException("FLOW_FINGERPRINT_WORKSPACE_NOT_LIVE",
                                                "Workspace is not owned and open.");
                if (!m.Property("files").Items.Any(f => f.String("path") == path) &&
                    !m.Property("ownedPaths").Items.Any(f => f.String() == path))
                    throw new FlowStepException("FLOW_FINGERPRINT_UNDECLARED",
                                                "File is not in the workspace manifest.");
                string dir = Path.GetFullPath(Path.Combine(
                    root, m.Boolean("importAssets") ? UPilotOutputPaths.ImportedWorkspaces : UPilotOutputPaths.FlowWorkspaces,
                    marker));
                if (!m.Boolean("importAssets"))
                {
                    string legacy = Path.GetFullPath(Path.Combine(root, UPilotOutputPaths.LegacyFlowWorkspaces, marker));
                    if (string.Equals(m.String("directory"), legacy, StringComparison.Ordinal)) dir = legacy;
                }
                if (!string.Equals(Path.GetFullPath(facts.String("path")), dir, StringComparison.Ordinal) ||
                    !string.Equals(Path.GetFullPath(m.String("directory")), dir, StringComparison.Ordinal))
                    throw new FlowStepException("FLOW_FINGERPRINT_WORKSPACE_NOT_LIVE",
                                                "Workspace directory identity changed.");
                markerFile = Path.Combine(dir, ".flow-owner");
                path = Path.Combine(dir, path);
            }
            string filename = Path.GetFullPath(Path.Combine(root, path));
            _cancel = new CancellationTokenSource();
            var token = _cancel.Token;
            _read = Task.Run(
                () =>
                {
                    void VerifyMarker()
                    {
                        if (owner == null)
                            return;
                        using var sha = SHA256.Create();
                        var expected = BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(owner)))
                                           .Replace("-", "")
                                           .ToLowerInvariant();
                        if (FlowReportWriter.ReadFileFingerprint("owner", markerFile, root, 2048, false, token)
                                .sha256 != expected)
                            throw new IOException("Workspace ownership marker changed.");
                    }
                    VerifyMarker();
                    var result = FlowFileFingerprintLease.Read(root, filename, Limit, missing, token);
                    try
                    {
                        VerifyMarker();
                        return result;
                    }
                    catch
                    {
                        result.Dispose();
                        throw;
                    }
                },
                token);
        }
        protected override void Observe(FlowCommittedPhase phase, FlowStepContext context)
        {
            if (!_read.IsCompleted)
                return;
            var lease = _read.GetAwaiter().GetResult();
            lease.Verify();
            var f = lease.Sample;
            if (_workspace != null && LiveFacts(phase) != _facts)
                throw new FlowStepException("FLOW_FINGERPRINT_WORKSPACE_NOT_LIVE",
                                            "Workspace changed during the read.");
            context.PublishOutput("exists", f != null);
            context.PublishOutput("size", f?.bytes ?? -1L);
            context.PublishOutput("sha256", f?.sha256 ?? "");
            Succeed();
        }
        public override void Cancel(FlowStepContext context)
        {
            _cancel?.Cancel();
            base.Cancel(context);
        }
        public override string Cleanup(FlowStepContext context)
        {
            _cancel?.Cancel();
            if (_read != null && !_read.IsCompleted)
                return ResultJson("Running");
            return base.Cleanup(context);
        }
        protected override void Release(FlowCommittedPhase phase)
        {
            _cancel?.Cancel();
            if (_read != null && !_read.IsCompleted)
                throw new IOException("Fingerprint worker release unverified.");
            if (_read?.Status == TaskStatus.RanToCompletion)
                _read.Result.Dispose();
            _ = _read?.Exception;
            _cancel?.Dispose();
            _cancel = null;
        }
    }
}
