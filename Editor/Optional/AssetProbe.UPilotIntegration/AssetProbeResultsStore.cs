// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Codingriver.AssetProbe.Editor;
using UnityEngine;

namespace CodingRiver.UPilot.AssetProbe
{
    /// <summary>Pure-value report IO and immutable terminal pagination. Never resumes a scan.</summary>
    public static class AssetProbeResultsStore
    {
        private const long MaximumReportBytes = 64L * 1024 * 1024;
        private static readonly string CursorSecret = Guid.NewGuid().ToString("N");

        public static Task<AssetProbeReportReceipt> WriteAsync(string project, AssetProbeStoredReport report, double remainingSeconds)
        {
            // The stopwatch starts before scheduling; worker starvation consumes the original budget.
            var clock = Stopwatch.StartNew();
            return Task.Run(() => Write(project, report, clock, Math.Min(15, remainingSeconds)));
        }

        private static AssetProbeReportReceipt Write(string project, AssetProbeStoredReport report, Stopwatch clock, double budget)
        {
            var receipt = new AssetProbeReportReceipt();
            string temporary = null;
            try
            {
                void Guard() { if (budget <= 0 || clock.Elapsed.TotalSeconds >= budget) throw new TimeoutException("AssetProbe report budget expired."); }
                Guard();
                string id = AssetProbeWire.RequireScanId(report.scanId);
                string directory = UPilotOutputPaths.Resolve(UPilotOutputPaths.AssetProbeReports + "/" + id, project);
                UPilotOutputRetention.RequireSafePath(directory);
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, "report.json");
                UPilotOutputRetention.RequireSafePath(path);
                var bytes = Encoding.UTF8.GetBytes(JsonUtility.ToJson(report));
                if (bytes.LongLength > MaximumReportBytes) throw new InvalidDataException("AssetProbe report exceeds 64 MiB.");
                Guard();
                temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(bytes, 0, bytes.Length);
                    stream.Flush(true);
                }
                Guard();
                // A report is immutable. An existing UUID is never overwritten.
                File.Move(temporary, path);
                temporary = null;
                receipt.path = path;
                Guard();
                var observed = File.ReadAllBytes(path);
                receipt.bytes = observed.LongLength;
                receipt.sha256 = Hash(observed);
                if (observed.LongLength != bytes.LongLength || receipt.sha256 != Hash(bytes)) throw new IOException("AssetProbe report readback mismatch.");
                Guard();
                receipt.verified = true;
                receipt.state = "verified";
                // Incomplete cleanup does not establish that the output owner has released its resources.
                if (report.scan.cleanupState == "verified" || report.scan.cleanupState == "completed")
                {
                    receipt.retentionRegistered = UPilotOutputRetention.Complete(project, "assetprobe:" + id,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), directories: new[] { directory }, files: new[] { path });
                    if (!receipt.retentionRegistered) receipt.error = "Output retention registration failed.";
                }
                Guard();
                return receipt;
            }
            catch (Exception ex)
            {
                receipt.state = ex is TimeoutException ? "timed_out" : "failed";
                receipt.error = ex.Message;
                CodingRiver.UPilot.Logger.LogException(new IOException("AssetProbe report write/readback failed; scanId=" + report.scanId, ex));
                return receipt;
            }
            finally
            {
                if (temporary != null)
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch (Exception ex)
                    {
                        receipt.temporaryCleanupVerified = false;
                        receipt.state = "failed";
                        receipt.error += " Temporary report cleanup is unverified: " + temporary;
                        CodingRiver.UPilot.Logger.LogException(new IOException("AssetProbe temporary report cleanup failed.", ex));
                    }
                }
            }
        }

        public static Task<AssetProbeStoredReport> ReadAsync(string project, string scanId)
        {
            var id = AssetProbeWire.RequireScanId(scanId);
            return Task.Run(() => {
                string path = UPilotOutputPaths.Resolve(UPilotOutputPaths.AssetProbeReports + "/" + id + "/report.json", project);
                UPilotOutputRetention.RequireSafePath(path);
                if (!File.Exists(path)) return null;
                if (new FileInfo(path).Length > MaximumReportBytes) throw new InvalidDataException("AssetProbe report exceeds 64 MiB.");
                var value = JsonUtility.FromJson<AssetProbeStoredReport>(File.ReadAllText(path));
                if (value == null || value.protocolVersion != 1 || value.scanId != id || value.scan?.scanId != id || !value.scan.terminal || string.IsNullOrEmpty(value.snapshotId))
                    throw new InvalidDataException("AssetProbe report identity or terminal state is invalid.");
                if (!string.Equals(Path.GetFullPath(value.scan.projectPath ?? ""), Path.GetFullPath(project),
                    Path.DirectorySeparatorChar == '\\' ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    throw new InvalidDataException("AssetProbe report belongs to a different project.");
                return value;
            });
        }

        public static AssetProbeResults Page(AssetProbeStoredReport snapshot, AssetProbeResultsQuery query)
        {
            if (snapshot == null || query == null || snapshot.scanId != AssetProbeWire.RequireScanId(query.scanId)) throw new ArgumentException("Unknown scanId.");
            if (snapshot.scan?.terminal != true) throw new InvalidOperationException("Result pages require a terminal snapshot.");
            if (query.pageSize < 1 || query.pageSize > 1000) throw new ArgumentException("pageSize must be 1..1000.");
            if (query.view != "detail" && query.view != "prefabSummary") throw new ArgumentException("Unsupported view.");
            if ((query.search?.Length ?? 0) > 4096) throw new ArgumentException("Search exceeds 4096 characters.");
            var filter = query.filters ?? new AssetProbeFilters();
            if (!string.IsNullOrEmpty(filter.status) && !Enum.TryParse(filter.status, out AuditResultStatus _)) throw new ArgumentException("Invalid status filter.");
            string binding = QueryBinding(snapshot.snapshotId, query, filter);
            int offset = DecodeCursor(query.continuationToken, binding);
            IEnumerable<AuditFinding> rows = snapshot.items ?? new List<AuditFinding>();
            rows = rows.Where(item => (string.IsNullOrEmpty(filter.status) || item.Status.ToString() == filter.status)
                && (string.IsNullOrEmpty(filter.resultType) || item.ResultType == filter.resultType)
                && (string.IsNullOrEmpty(filter.componentType) || item.ComponentType == filter.componentType)
                && (!filter.isTrigger.HasValue || item.IsTrigger == filter.isTrigger.Value)
                && (!filter.enabled.HasValue || item.Enabled == filter.enabled.Value)
                && (!filter.active.HasValue || item.Active == filter.active.Value)
                && (!filter.hasRigidbody.HasValue || item.HasRigidbody == filter.hasRigidbody.Value)
                && (string.IsNullOrEmpty(query.search) || Contains(SearchText(item), query.search)));
            if (query.view == "prefabSummary")
            {
                if (!SupportsSummary(snapshot)) throw new ArgumentException("prefabSummary is unavailable for this audit and scope.");
                rows = Summarize(rows, snapshot.scan.mode == "PrefabColliderStatistics");
            }
            switch (query.sortBy)
            {
                case "Default": break;
                case "Name": rows = rows.OrderBy(x => x.Name, StringComparer.Ordinal); break;
                case "Type": rows = rows.OrderBy(x => x.ResultType, StringComparer.Ordinal); break;
                case "Size": rows = rows.OrderBy(x => x.FileSizeBytes); break;
                case "Path": rows = rows.OrderBy(x => x.AssetPath ?? x.ScenePath, StringComparer.Ordinal); break;
                case "Depth": rows = rows.OrderBy(x => x.Depth); break;
                case "Status": rows = rows.OrderBy(x => x.Status); break;
                default: throw new ArgumentException("Unsupported sortBy.");
            }
            if (query.descending) rows = rows.Reverse();
            var selected = rows.ToList();
            if (offset > selected.Count) throw new ArgumentException("Continuation offset is outside this snapshot.");
            var result = new AssetProbeResults { scanId = snapshot.scanId, snapshotId = snapshot.snapshotId,
                status = snapshot.scan.status, terminal = true, coverage = snapshot.scan.coverage,
                view = query.view, total = selected.Count, offset = offset };
            // Detach every returned value, including nested count lists, from the retained snapshot.
            foreach (var row in selected.Skip(offset).Take(query.pageSize))
                result.items.Add(new AssetProbeResultRow { status = row.Status.ToString(), finding = JsonUtility.FromJson<AuditFinding>(JsonUtility.ToJson(row)) });
            result.hasMore = offset + result.items.Count < result.total;
            result.nextContinuationToken = result.hasMore ? EncodeCursor(offset + result.items.Count, binding) : "";
            return result;
        }

        private static bool Contains(string value, string search) => value?.IndexOf(search, StringComparison.OrdinalIgnoreCase) >= 0;
        private static string SearchText(AuditFinding item) => string.Join("|", new[] { item.ResultType, item.Name,
            item.AssetPath, item.EditAssetPath, item.ScenePath, item.SceneName, item.HierarchyPath, item.EditHierarchyPath,
            item.InstanceHierarchyPath, item.ComponentType, item.PropertyPath, item.Detail, item.DependencyPath,
            item.Layer, item.Tag, item.MatchedRule, item.EditWarning, item.IsTrigger ? "Trigger On" : "Trigger Off" });

        private static bool SupportsSummary(AssetProbeStoredReport report)
        {
            string mode = report.scan.mode;
            var request = string.IsNullOrEmpty(report.scan.requestJson) ? null : JsonUtility.FromJson<AuditRequest>(report.scan.requestJson);
            bool reverse = mode == "DirectReverseDependency" || mode == "RecursiveReverseDependency" || mode == "ReverseDependencyHierarchy" || mode == "SpriteExactReference";
            if (reverse) return true;
            if (request?.scope != "PrefabFolder" && request?.scope != "SelectedPrefab") return false;
            if (mode == "PrefabColliderStatistics") return true;
            if (!(new[] { "PrefabNested", "PrefabOverride", "PrefabReference", "PrefabDependencyHealth", "ComponentUsage", "MissingScript", "MissingSprite", "MissingReference", "HierarchyConvention", "UITextLocalization" }).Contains(mode)) return false;
            return report.items?.Count > 0 && report.items.All(x => (x.AssetPath ?? "").EndsWith(".prefab", StringComparison.OrdinalIgnoreCase));
        }

        private static IEnumerable<AuditFinding> Summarize(IEnumerable<AuditFinding> rows, bool collider)
        {
            foreach (var group in rows.Where(x => (x.AssetPath ?? "").EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) && (!collider || x.ResultType == "Collider"))
                .GroupBy(x => x.AssetPath, StringComparer.Ordinal))
            {
                var items = group.ToArray();
                yield return new AuditFinding { Id = Hash(Encoding.UTF8.GetBytes(group.Key)), AssetPath = group.Key,
                    Name = Path.GetFileName(group.Key), ResultType = "PrefabSummary", Count = items.Sum(x => Math.Max(1, x.Count)),
                    Status = items.Max(x => x.Status), Depth = items.Where(x => x.Depth > 0).Select(x => x.Depth).DefaultIfEmpty(0).Min(), IsDirect = items.Any(x => x.IsDirect),
                    TriggerOnCount = collider ? items.Count(x => x.IsTrigger) : 0,
                    TriggerOffCount = collider ? items.Count(x => !x.IsTrigger) : 0, EnabledCount = collider ? items.Count(x => x.Enabled) : 0,
                    DisabledCount = collider ? items.Count(x => !x.Enabled) : 0, ActiveCount = collider ? items.Count(x => x.Active) : 0,
                    InactiveCount = collider ? items.Count(x => !x.Active) : 0, RigidbodyCount = collider ? items.Count(x => x.HasRigidbody) : 0,
                    NoRigidbodyCount = collider ? items.Count(x => !x.HasRigidbody) : 0,
                    ComponentCounts = items.GroupBy(x => (collider ? x.ComponentType : x.ResultType) ?? "").Select(x => new AuditCountEntry { Name = x.Key, Count = x.Sum(y => Math.Max(1, y.Count)) }).ToList() };
            }
        }

        private static string QueryBinding(string snapshotId, AssetProbeResultsQuery query, AssetProbeFilters filter)
        {
            using var stream = new MemoryStream();
            new DataContractJsonSerializer(typeof(AssetProbeFilters)).WriteObject(stream, filter);
            return Hash(Encoding.UTF8.GetBytes(snapshotId + "\n" + query.view + "\n" + query.search + "\n" + query.sortBy + "\n" + query.descending + "\n" + query.pageSize + "\n" + Convert.ToBase64String(stream.ToArray())));
        }
        private static string EncodeCursor(int offset, string binding)
        {
            string body = offset + ":" + binding;
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(body + ":" + Hash(Encoding.UTF8.GetBytes(CursorSecret + body))));
        }
        private static int DecodeCursor(string token, string binding)
        {
            if (string.IsNullOrEmpty(token)) return 0;
            if (token.Length > 512) throw new ArgumentException("Invalid continuationToken.");
            string[] parts;
            try { parts = Encoding.UTF8.GetString(Convert.FromBase64String(token)).Split(':'); }
            catch (FormatException) { throw new ArgumentException("Invalid continuationToken."); }
            if (parts.Length != 3 || parts[1] != binding || !int.TryParse(parts[0], out var offset) || offset < 0 ||
                parts[2] != Hash(Encoding.UTF8.GetBytes(CursorSecret + parts[0] + ":" + parts[1])))
                throw new ArgumentException("Continuation token does not match this snapshot, filter, sort or Editor session.");
            return offset;
        }
        public static string Hash(byte[] bytes)
        {
            using var algorithm = SHA256.Create();
            return BitConverter.ToString(algorithm.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
        }
    }
}
