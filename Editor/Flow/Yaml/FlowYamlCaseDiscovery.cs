using System;
using System.IO;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Yaml
{
    /// <summary>FixtureCases is reserved for sources requiring an explicit caller-owned host binding.</summary>
    public static class FlowYamlCaseDiscovery
    {
        public static bool IsFixtureBoundPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("A YAML source path is required.", nameof(path));
            var parts = path.Replace('\\', '/').Split('/');
            return parts.Take(parts.Length - 1).Any(part => string.Equals(part, "FixtureCases", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Directory discovery never implicitly supplies a fixture. Explicit file calls remain available.</summary>
        public static string[] StandaloneFiles(string directory, SearchOption searchOption) =>
            Directory.GetFiles(directory, "*.yaml", searchOption).Where(path => !IsFixtureBoundPath(path))
                .OrderBy(path => path, StringComparer.Ordinal).ToArray();
    }
}
