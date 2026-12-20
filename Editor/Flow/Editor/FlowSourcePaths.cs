using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor.PackageManager;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    /// <summary>Immutable registered source roots. Capture Unity facts on the main thread; resolve/read on workers.</summary>
    public sealed class FlowSourcePaths
    {
        private readonly string _project;
        private readonly Dictionary<string, string> _packages;
        private static StringComparison Comparison => Path.DirectorySeparatorChar == '\\'
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        public FlowSourcePaths(string projectRoot, IEnumerable<KeyValuePair<string, string>> packages = null)
        {
            _project = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            _packages = (packages ?? Array.Empty<KeyValuePair<string, string>>()).ToDictionary(pair => pair.Key,
                pair => Path.GetFullPath(pair.Value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparer.Ordinal);
        }

        public static FlowSourcePaths Capture() => new FlowSourcePaths(Path.Combine(Application.dataPath, ".."),
            PackageInfo.GetAllRegisteredPackages().Select(package => new KeyValuePair<string, string>(package.name, package.resolvedPath)));

        // Pure logical normalization, also usable by disposable catalog caches without Unity APIs.
        public static string Normalize(string projectRoot, string requested)
        {
            string root = Path.GetFullPath(projectRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string value = string.IsNullOrWhiteSpace(requested) ? "Assets" : requested.Replace('\\', '/').TrimEnd('/');
            if (Path.IsPathRooted(value))
            {
                string absolute = Path.GetFullPath(value);
                if (!absolute.StartsWith(root + Path.DirectorySeparatorChar, Comparison))
                    throw new ArgumentException("Flow sources must use Assets or a registered Packages/<name> path.");
                value = absolute.Substring(root.Length + 1).Replace('\\', '/');
            }
            string[] parts = value.Split('/');
            if (parts.Any(part => part.Length == 0 || part == "." || part == ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new ArgumentException("Flow source path contains an unsafe segment.");
            if (string.Equals(parts[0], "Assets", Comparison)) parts[0] = "Assets";
            else if (parts[0] != "Packages" || parts.Length < 2)
                throw new ArgumentException("Flow source root must be Assets or Packages/<registered-package>.");
            return string.Join("/", parts);
        }

        // A folder dialog returns a physical path. Persist only its logical Unity path,
        // including for registered packages resolved outside the project directory.
        public string SelectDirectory(string requested)
        {
            if (string.IsNullOrWhiteSpace(requested)) throw new ArgumentException("请选择用例目录。");
            string logical = LogicalPath(requested);
            if (!Directory.Exists(Resolve(logical))) throw new ArgumentException("用例目录不存在或不是文件夹：" + logical);
            return logical;
        }

        public string CompilerFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            string file = path.Replace('\\', '/');
            try
            {
                if (file.StartsWith("Assets/", StringComparison.Ordinal) || file.StartsWith("Packages/", StringComparison.Ordinal))
                    return Normalize(_project, file);
                return LogicalPath(Path.GetFullPath(Path.Combine(_project, file)));
            }
            catch (Exception error) when (error is ArgumentException || error is NotSupportedException || error is IOException)
            { return file.Substring(file.LastIndexOf('/') + 1); }
        }

        private string LogicalPath(string requested)
        {
            string logical;
            if (Path.IsPathRooted(requested))
            {
                string absolute = Path.GetFullPath(requested).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                bool Under(string root) => string.Equals(root, absolute, Comparison)
                    || absolute.StartsWith(root + Path.DirectorySeparatorChar, Comparison);
                string assets = Path.Combine(_project, "Assets");
                if (Under(assets)) logical = Normalize(_project, absolute);
                else
                {
                    var matches = _packages.Where(item => Under(item.Value)).OrderByDescending(item => item.Value.Length).ToArray();
                    if (matches.Length == 0 || matches.Length > 1 && matches[0].Value.Length == matches[1].Value.Length)
                        throw new ArgumentException("Assets 外仅支持已注册 UPM 包（Packages/<包名>）内的目录。");
                    var package = matches[0];
                    logical = "Packages/" + package.Key + absolute.Substring(package.Value.Length).Replace('\\', '/');
                }
            }
            else logical = Normalize(_project, requested);
            return logical;
        }

        public string Resolve(string requested)
        {
            string logical = Normalize(_project, requested);
            string root, relative;
            if (logical == "Assets" || logical.StartsWith("Assets/", StringComparison.Ordinal))
            { root = Path.Combine(_project, "Assets"); relative = logical.Length == 6 ? "" : logical.Substring(7); }
            else
            {
                string[] parts = logical.Split('/');
                if (!_packages.TryGetValue(parts[1], out root))
                    throw new ArgumentException("Flow source package is not registered in the current project: " + parts[1]);
                relative = string.Join("/", parts.Skip(2));
            }
            string absolute = Path.GetFullPath(Path.Combine(root, relative));
            if (!string.Equals(absolute, root, Comparison) && !absolute.StartsWith(root + Path.DirectorySeparatorChar, Comparison))
                throw new ArgumentException("Flow source path escapes its registered root.");
            // Check every existing ancestor, including a registered root's parents. Never follow a link to another source.
            for (string current = absolute; current != null; current = Path.GetDirectoryName(current))
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Flow source links are not followed: " + current);
            return absolute;
        }
    }
}
