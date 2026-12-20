using System;
using System.Collections.Generic;

namespace Codingriver.AssetProbe.Editor
{
    internal sealed class PrefabDependencyGraphAnalysis
    {
        public readonly Dictionary<string, HashSet<string>> Graph = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        public readonly Dictionary<string, int> Incoming = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public readonly List<List<string>> Cycles = new List<List<string>>();
    }

    internal static class PrefabDependencyGraphAnalyzer
    {
        // Pure data helper retained for small callers. The scan uses the cooperative iterator below.
        public static PrefabDependencyGraphAnalysis Analyze(IReadOnlyDictionary<string, HashSet<string>> source)
        {
            PrefabDependencyGraphAnalysis result = null;
            foreach (bool heartbeat in AnalyzeIncrementally(source, value => result = value)) { }
            return result;
        }

        public static IEnumerable<bool> AnalyzeIncrementally(IReadOnlyDictionary<string, HashSet<string>> source,
            Action<PrefabDependencyGraphAnalysis> completed)
        {
            var analysis = new PrefabDependencyGraphAnalysis();
            var reverse = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            int operations = 0;
            foreach (string node in source.Keys)
            {
                analysis.Graph[node] = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                analysis.Incoming[node] = 0;
                reverse[node] = new List<string>();
                if (++operations % 128 == 0) yield return true;
            }
            foreach (var pair in source)
            {
                foreach (string dependency in pair.Value)
                {
                    analysis.Graph[pair.Key].Add(dependency);
                    if (reverse.TryGetValue(dependency, out var incoming))
                    {
                        incoming.Add(pair.Key);
                        analysis.Incoming[dependency]++;
                    }
                    if (++operations % 128 == 0) yield return true;
                }
            }
            // Iterative Kosaraju traversal avoids recursive stack overflow on deep dependency chains.
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var finished = new List<string>();
            var walk = new Stack<KeyValuePair<string, bool>>();
            foreach (string root in source.Keys)
            {
                if (visited.Contains(root)) continue;
                walk.Push(new KeyValuePair<string, bool>(root, false));
                while (walk.Count > 0)
                {
                    var next = walk.Pop();
                    if (next.Value) finished.Add(next.Key);
                    else if (visited.Add(next.Key))
                    {
                        walk.Push(new KeyValuePair<string, bool>(next.Key, true));
                        foreach (string child in analysis.Graph[next.Key])
                        {
                            if (analysis.Graph.ContainsKey(child) && !visited.Contains(child))
                                walk.Push(new KeyValuePair<string, bool>(child, false));
                            if (++operations % 128 == 0) yield return true;
                        }
                    }
                    if (++operations % 128 == 0) yield return true;
                }
            }
            visited.Clear();
            var pending = new Stack<string>();
            for (int i = finished.Count - 1; i >= 0; i--)
            {
                string root = finished[i];
                if (!visited.Add(root)) continue;
                var component = new List<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    string node = pending.Pop();
                    component.Add(node);
                    foreach (string previous in reverse[node])
                    {
                        if (visited.Add(previous)) pending.Push(previous);
                        if (++operations % 128 == 0) yield return true;
                    }
                    if (++operations % 128 == 0) yield return true;
                }
                if (component.Count > 1 || analysis.Graph[root].Contains(root)) analysis.Cycles.Add(component);
            }
            completed(analysis);
        }
    }
}
