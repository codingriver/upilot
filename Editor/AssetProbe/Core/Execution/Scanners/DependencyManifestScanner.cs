using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using PackageInfo = UnityEditor.PackageManager.PackageInfo;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class DependencyManifestScanner : AuditScanner
    {
        internal DependencyManifestScanner(AuditRequest request, AuditResultSet result) : base(request, result) { }

        internal override IEnumerable<AuditResultItem> Scan()
        {
            var roots = new SortedSet<string>(StringComparer.Ordinal);
            var assets = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var input in Request.rootAssets.Distinct(StringComparer.Ordinal))
            {
                var guid = Guid.TryParseExact(input, "N", out _) ? input :
                    AssetDatabase.AssetPathToGUID(input, AssetPathToGUIDOptions.OnlyExistingAssets);
                var path = string.IsNullOrEmpty(guid) ? null : AssetDatabase.GUIDToAssetPath(guid);
                if (string.IsNullOrEmpty(path) || AssetDatabase.IsValidFolder(path) ||
                    string.IsNullOrEmpty(AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets)))
                {
                    ScanReport.RegisterSkipped(input, "unresolved_root");
                    yield return new AuditResultItem { Id = input, Name = input, AssetPath = input,
                        ResultType = "Unresolved", FileSizeBytes = -1, Status = AuditResultStatus.Warning, Detail = "入口不存在或不是资产文件" };
                    continue;
                }
                roots.Add(path);
            }

            var inputs = roots.ToArray();
            for (int first = 0; first < inputs.Length; first += 128)
            {
                var batch = inputs.Skip(first).Take(128).ToArray();
                assets.UnionWith(AssetDatabase.GetDependencies(batch, true));
                yield return YieldHeartbeat("读取 Unity 递归依赖", (float)first / inputs.Length);
            }
            assets.UnionWith(roots);
            foreach (string path in assets)
            {
                string physical = path;
                if (path.StartsWith("Packages/", StringComparison.Ordinal))
                {
                    var package = PackageInfo.FindForAssetPath(path);
                    if (package != null && path.StartsWith(package.assetPath + "/", StringComparison.Ordinal))
                        physical = Path.Combine(package.resolvedPath, path.Substring(package.assetPath.Length + 1));
                }
                var file = new FileInfo(physical);
                var guid = AssetDatabase.AssetPathToGUID(path, AssetPathToGUIDOptions.OnlyExistingAssets);
                var type = AssetDatabase.GetMainAssetTypeAtPath(path);
                ScanReport.RegisterSuccess(path);
                yield return new AuditResultItem { Id = path, Name = Path.GetFileName(path), Guid = guid,
                    AssetPath = path, FileSizeBytes = file.Exists ? file.Length : -1, ComponentType = type?.Name ?? "",
                    ResultType = roots.Contains(path) ? "Root" : "Dependency", Status = AuditResultStatus.Info };
            }
        }
    }
}
