using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace CodingRiver.UPilot
{
    /// <summary>Data-only readers for declared timing evidence. Never discover or execute a provider while exporting.</summary>
    public static class TimingEvidence
    {
        public static bool Supported(string kind) => kind == "performance.timings" || kind == "methodProfiler" ||
            kind == "xforge.list-timing";
        public static string RenderFile(TimingTables tables, string project, string path, long bytes, string sha256,
            string kind, string run, Action guard)
        {
            if (!Supported(kind)) return "";
            guard?.Invoke(); path = Path.GetFullPath(Path.Combine(project, path));
            UPilotOutputRetention.RequireSafePath(path);
            if (!UPilotOutputRetention.IsInside(path,project) || bytes < 1 || bytes > 32*1024*1024 || new FileInfo(path).Length != bytes)
                throw new InvalidDataException("Timing artifact path or size invalid.");
            using var stream = File.OpenRead(path); using var hash = SHA256.Create();
            if (!string.Equals(BitConverter.ToString(hash.ComputeHash(stream)).Replace("-",""),sha256,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Timing artifact hash mismatch.");
            stream.Position = 0; using var reader = JsonReaderWriterFactory.CreateJsonReader(stream,new XmlDictionaryReaderQuotas { MaxDepth=64, MaxStringContentLength=1048576, MaxArrayLength=1000000 });
            var root = XElement.Load(reader); guard?.Invoke();
            if (Text(root,"runId") != run) throw new InvalidDataException("Timing artifact run mismatch.");
            IEnumerable<TimingPopulation> groups = kind == "methodProfiler" ? Methods(root,run) : kind == "performance.timings" ? Portable(root,run) : ListTimings(root,run);
            var text = new StringBuilder(); foreach(var group in groups) { guard?.Invoke(); text.Append(tables.Render(group)); }
            return text.ToString();
        }
        private static string Text(XElement e,string k) => e.Element(k)?.Value ?? throw new InvalidDataException("Missing timing field: " + k);
        private static int Int(XElement e,string k) => int.Parse(Text(e,k),CultureInfo.InvariantCulture);
        private static double Number(XElement e,string k) => double.Parse(Text(e,k),CultureInfo.InvariantCulture);
        private static IEnumerable<XElement> Items(XElement e,string k) => (e.Element(k) ?? throw new InvalidDataException("Missing " + k)).Elements();
        private static string Key(XElement e) => (string)e.Attribute("item") ?? e.Name.LocalName;
        private static double Factor(XElement e) { var hz=Number(e,"ticksPerSecond"); if(!(hz>0)||double.IsInfinity(hz)) throw new InvalidDataException("Invalid clock"); return 1000/hz; }
        private static IEnumerable<TimingPopulation> Portable(XElement root,string run)
        {
            if(Int(root,"version")!=1) throw new InvalidDataException("Unsupported timing evidence version");
            foreach(var g in Items(root,"populations")) {
                var p=new TimingPopulation(run+" / "+Text(g,"scenario"),Text(g,"unit"),Int(g,"rounds"),Text(g,"coverage"));
                foreach(var pt in Items(g,"points")) { var name=Text(pt,"name");p.Declare(name);
                    foreach(var v in Items(pt,"samples")) p.Add(name,Int(v,"round"),Number(v,"duration")); }
                yield return p;
            }
        }
        private static IEnumerable<TimingPopulation> Methods(XElement root,string run)
        {
            double scale=Factor(root); var methods=Items(root,"methods").Select(m=>Text(m,"id")).ToArray();
            var rows=Items(root,"samples").ToArray(); var coverage=Text(root,"samplingStatus");
            string unit=Text(root,"measurement")=="inclusivePerMethodCall"?"ms/调用":"ms/有命中的根调用";
            foreach(var group in rows.Select(r=>Text(r,"eventKind")).Distinct().DefaultIfEmpty("NoHits")) {
                var p=new TimingPopulation(run+" / "+Text(root,"sessionId")+" / "+group,unit,0,coverage);foreach(var method in methods)p.Declare(method);
                foreach(var r in rows.Where(r=>Text(r,"eventKind")==group)) {
                    var calls=Items(r,"calls").ToArray(); var ticks=Items(r,"ticks").ToArray();
                    if(calls.Length!=methods.Length || ticks.Length!=methods.Length) throw new InvalidDataException("Invalid method timing width");
                    for(int i=0;i<methods.Length;i++) if((long)calls[i]>0) p.Add(methods[i],0,(long)ticks[i]*scale);
                }
                yield return p;
            }
        }
        private static Dictionary<string,double> EventCosts(XElement f,double scale)
        {
            var costs=new Dictionary<string,double>{{"GUI", Number(f,"TotalTicks")*scale}};
            foreach(var e in Items(f,"Sections")) costs.Add("sections/"+Key(e), Number(e,"Ticks")*scale);
            foreach(var g in Items(f,"Groups")) foreach(var e in g.Elements()) costs.Add("groups/"+Key(g)+"/"+Key(e), Number(e,"Ticks")*scale);
            return costs;
        }
        // Generic scroll driver: match wheel to an observed moving Repaint, not every GUI callback.
        private static IEnumerable<TimingPopulation> ListTimings(XElement root,string run)
        {
            double scale=Factor(root);
            if(Text(root,"scenario")=="open-and-first-expand") {
                foreach(var group in Items(root,"samples").GroupBy(f=>(Text(f,"Segment"),Text(f,"Kind")))) {
                    var observed=new TimingPopulation(run+" / "+group.Key.Item1+" / "+group.Key.Item2,"ms/GUI 事件");
                    foreach(var f in group) foreach(var cost in EventCosts(f,scale))observed.Add(cost.Key,0,cost.Value);
                    yield return observed;
                }
                yield break;
            }
            int rounds=Int(root,"rounds");
            int excluded=0;
            if (!Items(root,"wheels").Any() && Text(root,"scenario")!="open-and-scroll") yield break;
            var frames=Items(root,"samples").ToDictionary(s=>Int(s,"Sequence"));var seen=new HashSet<int>();
            var data=new List<(int round,Dictionary<string,double> costs)>();
            foreach(var w in Items(root,"wheels")) {
                if(Math.Abs(Number(w,"Before")-Number(w,"After"))<=.01)continue;
                // Older reports predate recovery; newer ones explicitly flag interrupted input intervals.
                if(w.Element("FocusInterrupted")!=null && (bool)w.Element("FocusInterrupted")) { excluded++; continue; }
                int seq=Int(w,"AfterSequence");var f=frames[seq];
                if(!seen.Add(seq)||Text(f,"Kind")!="Repaint"||Int(f,"Wheel")!=Int(w,"Index"))throw new InvalidDataException("Unmatched moving repaint");
                var costs=EventCosts(f,scale);
                data.Add((Int(w,"Round"),costs));
            }
            // These are sparse per-event counters: a scope which did not run contributes zero to that event, not to per-call statistics.
            var provenance=root.Element("scrollFocus");
            if(provenance?.Element("cleanMovingRepaints")!=null && (Int(provenance,"cleanMovingRepaints")!=data.Count || Int(provenance,"excludedMovingRepaints")!=excluded))
                throw new InvalidDataException("Scroll coverage counts do not match the wheel receipts.");
            var p=new TimingPopulation(run+" / "+Text(root,"scenario"),"ms/移动重绘",rounds,
                data.Count==0?"NoCleanSamples":excluded==0?"Observed":"Clean only; excluded moving repaints: "+excluded);
            p.Declare("GUI");
            var keys=data.SelectMany(x=>x.costs.Keys).Distinct().ToArray();
            if((long)keys.Length*data.Count>2000000)throw new InvalidDataException("Timing observation limit exceeded.");
            foreach(var key in keys) foreach(var row in data)
                p.Add(key,row.round,row.costs.TryGetValue(key,out var value)?value:0);
            yield return p;
        }
    }
}
