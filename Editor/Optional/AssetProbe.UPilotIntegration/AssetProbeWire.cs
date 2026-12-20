// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Runtime.Serialization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Codingriver.AssetProbe.Editor;
using UnityEngine;

namespace CodingRiver.UPilot.AssetProbe
{
    [Serializable] public sealed class AssetProbeMessage { public AssetProbeRequest payload; }
    [Serializable] public sealed class AssetProbeRequest
    {
        public string scanId, expectedServerLifecycleId, serverLifecycleId, auditType;
        public AssetProbeScope scope;
        public AuditRequest options;
        public AssetProbeRules rules;
        public int timeoutSec = 600;
    }
    [Serializable] public sealed class AssetProbeScope
    {
        public string kind, folder, targetAssetPath, targetGuid, targetLocalFileId;
        public string rootGlobalObjectId, targetGlobalObjectId;
    }
    [Serializable] public sealed class AssetProbeRules
    {
        public string source;
        public AssetProbeRuleTemplate template;
    }
    [Serializable] public sealed class AssetProbeRuleTemplate
    {
        public bool enableIgnoreRules = true, enableWhitelistRules, useWhitelistAsScanScope = true, showIgnoredResults;
        public AssetProbeRule[] ignoreRules, whitelistRules;
    }
    [Serializable] public sealed class AssetProbeRule
    {
        public bool enabled = true, matchCase;
        public string name, target, matchType, pattern, note;
    }
    [Serializable] public sealed class AssetProbeIdMessage { public AssetProbeId payload; }
    [Serializable] public sealed class AssetProbeId { public string scanId; }
    [Serializable, DataContract] public sealed class AssetProbeResultsMessage { [DataMember] public AssetProbeResultsQuery payload; }
    [Serializable, DataContract] public sealed class AssetProbeResultsQuery
    {
        [DataMember]
        public string scanId, view = "detail", search = "", sortBy = "Default", continuationToken = "";
        [DataMember]
        public int pageSize = 200;
        [DataMember]
        public bool descending;
        [DataMember]
        public AssetProbeFilters filters = new AssetProbeFilters();
    }
    [Serializable, DataContract] public sealed class AssetProbeFilters
    {
        [DataMember]
        public string status = "", resultType = "", componentType = "";
        [DataMember]
        public bool? isTrigger, enabled, active, hasRigidbody;
    }
    [Serializable] public sealed class AssetProbeReportReceipt
    {
        public string state = "pending", path = "", sha256 = "", error = "";
        public long bytes;
        public bool verified, retentionRegistered;
        public bool workerPending, temporaryCleanupVerified = true;
    }
    [Serializable] public sealed class AssetProbeStatus
    {
        public bool ok = true, terminal;
        public string scanId, snapshotId, status;
        public AuditRunStatus scan;
        public AssetProbeReportReceipt report;
    }
    [Serializable] public sealed class AssetProbeStoredReport
    {
        public int protocolVersion = 1;
        public string scanId, snapshotId, serverLifecycleId;
        public AuditRunStatus scan;
        public List<AuditFinding> items;
    }
    [Serializable] public sealed class AssetProbeResultRow
    {
        public string status;
        public AuditFinding finding;
    }
    [Serializable] public sealed class AssetProbeResults
    {
        public bool ok = true, terminal, hasMore;
        public string scanId, snapshotId, status, coverage, view, nextContinuationToken;
        public int total, offset;
        public List<AssetProbeResultRow> items = new List<AssetProbeResultRow>();
    }
    [Serializable] public sealed class AssetProbeAuditCapability
    {
        public string auditType;
        public string[] scopes;
        public string[] allowedOptions;
        public string[] views;
        public bool summaryRequiresPrefabSources = true;
        public bool readOnly = true;
    }
    [Serializable] public sealed class AssetProbeCatalog
    {
        public int protocolVersion = 1;
        public bool compiled = true, enabled, callableNow, hasActiveWork, cleanupPending, uguiAvailable;
        public string reason, activeScanId, activeWorkKind, activeWorkId;
        public AssetOperationCatalog operationCapabilities;
        public int defaultTimeoutSec = 600, minTimeoutSec = 60, maxTimeoutSec = 7200;
        public int defaultPageSize = 200, maxPageSize = 1000;
        public AssetProbeAuditCapability[] supportedAudits;
    }

    public static class AssetProbeWire
    {
        public static AssetProbeRequest ReadScanRequest(string json)
        {
            var payload = JsonUtility.FromJson<AssetProbeMessage>(json)?.payload;
            if (payload == null) throw new ArgumentException("A scan payload is required.");
            // Apply a partial options object onto explicit defaults. FromJson may zero omitted fields.
            payload.options = new AuditRequest();
            using var reader = JsonReaderWriterFactory.CreateJsonReader(Encoding.UTF8.GetBytes(json), XmlDictionaryReaderQuotas.Max);
            var payloadNode = XElement.Load(reader).Element("payload");
            var options = payloadNode?.Element("options");
            if (options != null && (string)options.Attribute("type") != "null")
            {
                using var stream = new MemoryStream();
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(stream, Encoding.UTF8, false))
                {
                    new XElement("root", options.Attributes(), options.Nodes()).WriteTo(writer);
                    writer.Flush();
                }
                JsonUtility.FromJsonOverwrite(Encoding.UTF8.GetString(stream.ToArray()), payload.options);
            }
            var rules = payloadNode?.Element("rules");
            if (rules == null || (string)rules.Attribute("type") == "null")
                payload.rules = new AssetProbeRules { source = "none" };
            else if (payload.rules?.source == "none")
            {
                var template = rules.Element("template");
                if (template != null && (string)template.Attribute("type") != "null")
                    throw new ArgumentException("rules none cannot include template.");
                payload.rules.template = null;
            }
            return payload;
        }
        public static string RequireScanId(string scanId)
        {
            if (scanId == null || scanId.Length != 36 || !Guid.TryParseExact(scanId, "D", out var parsed))
                throw new ArgumentException("scanId must be a hyphenated UUID.");
            return parsed.ToString("D");
        }

        public static T ReadStructured<T>(string json)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
            return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(stream);
        }

        public static AuditRequest ToAuditRequest(AssetProbeRequest input)
        {
            if (input?.scope == null) throw new ArgumentException("An explicit scope is required.");
            if (input.timeoutSec < 60 || input.timeoutSec > 7200) throw new ArgumentException("timeoutSec must be 60..7200.");
            if (!Enum.TryParse(input.auditType, false, out AuditMode mode) || mode.ToString() != input.auditType ||
                !Enum.IsDefined(typeof(AuditMode), mode) || (int)mode >= 16 && (int)mode <= 18)
                throw new ArgumentException("Unsupported auditType.");
            if (Array.IndexOf(Scopes(mode), input.scope.kind) < 0) throw new ArgumentException("Unsupported scope for auditType.");
            var request = input.options == null ? new AuditRequest() : JsonUtility.FromJson<AuditRequest>(JsonUtility.ToJson(input.options));
            request.scanId = RequireScanId(input.scanId);
            request.mode = mode.ToString();
            request.scope = input.scope.kind == "Asset" || input.scope.kind == "AssetSearch" ? "PrefabFolder" : input.scope.kind;
            request.folder = input.scope.kind == "AssetFolder" || input.scope.kind == "PrefabFolder" || input.scope.kind == "AssetSearch" ? input.scope.folder : "Assets";
            request.targetAssetPath = input.scope.targetAssetPath;
            request.targetGuid = input.scope.targetGuid;
            request.targetGlobalObjectId = input.scope.targetGlobalObjectId;
            request.rootGlobalObjectId = input.scope.rootGlobalObjectId;
            request.targetLocalFileId = 0;
            if (!string.IsNullOrEmpty(input.scope.targetLocalFileId) && !long.TryParse(input.scope.targetLocalFileId, out request.targetLocalFileId))
                throw new ArgumentException("targetLocalFileId must be a signed 64-bit decimal string.");
            request.timeoutSeconds = input.timeoutSec;
            request.rules = ConvertRules(input.rules);
            // MCP never imports machine preferences, even if a client supplies extra option fields.
            request.indexSettings = new DependencyIndexLocalSettings();
            return request;
        }

        public static AuditConfigTemplate ConvertRules(AssetProbeRules input)
        {
            if (input == null || input.source == "none")
            {
                if (input?.template != null) throw new ArgumentException("rules none cannot include template.");
                return new AuditConfigTemplate { Name = "MCP: none", EnableIgnoreRules = false, EnableWhitelistRules = false };
            }
            if (input.source != "inline" || input.template == null) throw new ArgumentException("rules require none or inline with template.");
            var value = input.template;
            return new AuditConfigTemplate {
                Name = "MCP: inline", EnableIgnoreRules = value.enableIgnoreRules,
                EnableWhitelistRules = value.enableWhitelistRules, UseWhitelistAsScanScope = value.useWhitelistAsScanScope,
                ShowIgnoredResults = value.showIgnoredResults, IgnoreRules = ConvertRules(value.ignoreRules),
                WhitelistRules = ConvertRules(value.whitelistRules),
            };
        }

        private static List<AuditConfigRule> ConvertRules(AssetProbeRule[] values)
        {
            if (values?.Length > 256) throw new ArgumentException("At most 256 rules per list.");
            var result = new List<AuditConfigRule>();
            foreach (var value in values ?? Array.Empty<AssetProbeRule>())
            {
                if (value == null || !Enum.TryParse(value.target, false, out AuditRuleTarget target) || target.ToString() != value.target || !Enum.IsDefined(typeof(AuditRuleTarget), target) ||
                    !Enum.TryParse(value.matchType, false, out AuditRuleMatchType match) || match.ToString() != value.matchType || !Enum.IsDefined(typeof(AuditRuleMatchType), match) || (value.pattern?.Length ?? 0) > 4096)
                    throw new ArgumentException("Invalid rule target, matcher or pattern.");
                result.Add(new AuditConfigRule { Enabled = value.enabled, Name = value.name, Target = target,
                    MatchType = match, Pattern = value.pattern, MatchCase = value.matchCase, Note = value.note });
            }
            return result;
        }

        public static string[] Scopes(AuditMode mode)
        {
            if ((int)mode <= 3) return new[] { "AssetSearch" };
            if ((int)mode <= 6) return new[] { "Asset" };
            if ((int)mode <= 9 || mode == AuditMode.PrefabReference) return new[] { "PrefabFolder", "SelectedPrefab" };
            if (mode == AuditMode.SceneObjectReference || mode == AuditMode.SceneObjectStatistics) return new[] { "CurrentScene", "LoadedScenes", "SelectedRoot" };
            if (mode == AuditMode.DependencyManifest) return new[] { "AssetSet" };
            if (mode == AuditMode.CleanupCandidates) return new[] { "AssetFolder" };
            if (mode == AuditMode.PrefabDependencyHealth) return new[] { "PrefabFolder" };
            if (mode == AuditMode.PrefabColliderStatistics) return new[] { "PrefabFolder", "SelectedPrefab", "CurrentScene", "SelectedRoot" };
            return new[] { "PrefabFolder", "SelectedPrefab", "CurrentScene", "LoadedScenes", "SelectedRoot" };
        }
    }
}
