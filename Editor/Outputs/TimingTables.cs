using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;

namespace CodingRiver.UPilot
{
    /// <summary>One comparable population. Zero rounds means that no round identities were recorded.</summary>
    public sealed class TimingPopulation
    {
        internal readonly SortedDictionary<string, Dictionary<int, List<double>>> Points =
            new SortedDictionary<string, Dictionary<int, List<double>>>(StringComparer.Ordinal);
        public readonly string Scenario, Unit, Coverage;
        public readonly int Rounds;
        public TimingPopulation(string scenario, string unit, int rounds = 0, string coverage = "Observed")
        {
            if (rounds < 0 || rounds > 10000) throw new ArgumentOutOfRangeException(nameof(rounds));
            Scenario = scenario; Unit = unit; Rounds = rounds; Coverage = coverage;
        }
        public void Declare(string point)
        {
            if (string.IsNullOrWhiteSpace(point)) throw new InvalidDataException("Timing point name required.");
            if (Points.ContainsKey(point)) return;
            if (Points.Count >= 4096 || (long)(Points.Count + 1) * Math.Max(1,Rounds) > 100000)
                throw new InvalidDataException("Timing report point/round limit exceeded.");
            Points.Add(point,new Dictionary<int,List<double>>());
        }
        public void Add(string point, int round, double duration)
        {
            if (round < (Rounds == 0 ? 0 : 1) || round > Rounds || duration < 0 || double.IsNaN(duration) || double.IsInfinity(duration))
                throw new InvalidDataException("Invalid timing observation.");
            Declare(point);
            if (!Points[point].TryGetValue(round, out var values)) Points[point][round] = values = new List<double>();
            values.Add(duration);
        }
    }

    /// <summary>Pure, per-export accumulator. A detail link is meaningful only after its owner persists both outputs.</summary>
    public sealed class TimingTables
    {
        private readonly StringBuilder _csv = new StringBuilder();
        public string DetailCsv => _csv.Length == 0 ? null : _csv.ToString();
        public readonly string DetailFile;
        public TimingTables(string reportIdentity = null)
        {
            if (reportIdentity == null) { DetailFile = "round-timings.csv"; return; }
            using var hash = System.Security.Cryptography.SHA256.Create();
            DetailFile = "round-timings-" + BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(reportIdentity))).Replace("-", "").ToLowerInvariant() + ".csv";
        }
        internal static string Cell(string s) => WebUtility.HtmlEncode(s ?? "").Replace("|", "&#124;").Replace("[", "&#91;").Replace("]", "&#93;").Replace("\r", " ").Replace("\n", " ");
        internal static string Num(double n) => n.ToString("0.00####", CultureInfo.InvariantCulture);
        private long _detailRows;
        private static string Csv(string value)
        {
            string s = value ?? "";
            if (s.Length > 0 && ("=+-@\t\r\n".Contains(s[0]) || (s.TrimStart().Length > 0 && "=+-@".Contains(s.TrimStart()[0])))) s = "'" + s;
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }
        private readonly struct Stats
        {
            public readonly int N;
            public readonly string Mean, P95, Max;
            public Stats(IEnumerable<double> input)
            {
                var sorted = input.OrderBy(n => n).ToArray(); N = sorted.Length;
                Mean = N == 0 ? "—" : Num(sorted.Average());
                P95 = N == 0 ? "—" : Num(sorted[(int)Math.Ceiling(.95 * N) - 1]);
                Max = N == 0 ? "—" : Num(sorted[N - 1]);
            }
        }
        public string Render(TimingPopulation p)
        {
            var b = new StringBuilder().Append("\n### ").AppendLine(Cell(p.Scenario));
            b.Append("\nCoverage: ").Append(Cell(p.Coverage)).Append("; 单位：").AppendLine(Cell(p.Unit));
            int shown = Math.Min(3, p.Rounds);
            if (shown == 0) b.AppendLine("未记录轮次；只展示总体。");
            if (p.Rounds > shown) {
                b.AppendLine($"仅展示前 3 轮，共 {p.Rounds} 轮。[查看全部 {p.Rounds} 轮明细]({DetailFile})");
                _detailRows = checked(_detailRows + (long)p.Rounds*p.Points.Count);
                if (_detailRows > 100000) throw new InvalidDataException("Timing detail row limit exceeded.");
                if (_csv.Length == 0) _csv.AppendLine("scenario,point,unit,round,coverage,N,mean,p95,max");
            }
            b.Append("\n| 耗时点 |");
            for (int r = 1; r <= shown; r++) b.Append($" 第 {r} 轮均值 (N) |");
            b.AppendLine(" 总体均值 | 总 N | 总体 P95 | 最大值 |");
            b.AppendLine("|" + string.Concat(Enumerable.Repeat(" --- |", 5 + shown)));
            foreach (var pair in p.Points) {
                b.Append("| ").Append(Cell(pair.Key)).Append(" |");
                foreach (int r in Enumerable.Range(1, p.Rounds)) {
                    pair.Value.TryGetValue(r, out var v); var x = new Stats((IEnumerable<double>)v ?? Enumerable.Empty<double>());
                    if (r <= shown) b.Append($" {x.Mean} ({x.N}) |");
                    if (p.Rounds > shown) _csv.AppendLine(string.Join(",", new[]{p.Scenario,pair.Key,p.Unit,r.ToString(CultureInfo.InvariantCulture),x.N==0?"NoSamples":p.Coverage,x.N.ToString(CultureInfo.InvariantCulture),x.Mean,x.P95,x.Max}.Select(Csv)));
                }
                var all = new Stats(pair.Value.Values.SelectMany(x => x));
                b.AppendLine($" {all.Mean} | {all.N} | {all.P95} | {all.Max} |");
            }
            return b.ToString();
        }
    }
}
