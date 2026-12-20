using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;

namespace CodingRiver.UPilot.Flow
{
    public enum TraceAccessor { Get, Set }
    public sealed class TraceTargetKeyResult
    {
        public string CanonicalKey { get; internal set; } = "";
        public string Code { get; internal set; } = "";
        public bool Ok => Code.Length == 0;
    }
    public sealed class TraceTargetCheck
    {
        public string Resolution { get; internal set; } = "Invalid";
        public string Support { get; internal set; } = "NotChecked";
        public string CanonicalKey { get; internal set; } = "";
        public string Code { get; internal set; } = "";
        public string Reason { get; internal set; } = "";
        public string[] Candidates { get; internal set; } = Array.Empty<string>();
        /// <summary>当前解析到的声明类型和成员签名；仅返回描述，不暴露可执行委托。</summary>
        public string[] ResolvedSignatures => Members.Where(m => m != null).Select(m =>
            m.DeclaringType.Assembly.GetName().Name + "/" + m.DeclaringType.FullName + "::" + m).ToArray();
        public bool Eligible => Resolution == "Unique" && Support == "Eligible" && Code.Length == 0;
        internal MethodInfo[] Members = Array.Empty<MethodInfo>();
    }
    /// <summary>元数据选择器；不读取属性值、不执行目标、不申请安装句柄。</summary>
    public static class FlowTraceTargets
    {
        internal const BindingFlags Declared = BindingFlags.DeclaredOnly | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        static string Prefix(Type t) => t.Assembly.GetName().Name + "/" + t.FullName + "::";
        static string Types(ParameterInfo[] parameters) => string.Join(",", parameters.Select(p => p.ParameterType.FullName));
        static string PropertyKey(PropertyInfo p, bool get) => (get ? "get:" : "set:") + Prefix(p.DeclaringType) + p.Name +
            (p.GetIndexParameters().Length == 0 ? "" : "[" + Types(p.GetIndexParameters()) + "]");
        static string MethodKey(MethodInfo m) => "method:" + Prefix(m.DeclaringType) + m.Name + "(" + Types(m.GetParameters()) + ")";
        static string Canonical(MethodInfo m)
        {
            if (m.IsSpecialName) foreach (var p in m.DeclaringType.GetProperties(Declared))
            { if (p.GetGetMethod(true) == m) return PropertyKey(p,true); if (p.GetSetMethod(true) == m) return PropertyKey(p,false); }
            return MethodKey(m);
        }
        public static TraceTargetKeyResult GetTargetKey(MethodInfo method)
        {
            if (method?.DeclaringType == null || method.Module.Assembly.IsDynamic) return new TraceTargetKeyResult { Code="TRACER_TARGET_INVALID" };
            var check = Resolve(Canonical(method));
            return check.Members.Length == 1 && check.Members[0].Module == method.Module && check.Members[0].MetadataToken == method.MetadataToken
                ? new TraceTargetKeyResult { CanonicalKey=check.CanonicalKey } : new TraceTargetKeyResult { Code=check.Code.Length==0 ? "TRACER_TARGET_AMBIGUOUS" : check.Code };
        }
        public static TraceTargetKeyResult GetTargetKey(PropertyInfo property, TraceAccessor side)
        {
            if (property == null || !Enum.IsDefined(typeof(TraceAccessor),side)) return new TraceTargetKeyResult { Code="TRACER_TARGET_INVALID" };
            var m=side==TraceAccessor.Get ? property.GetGetMethod(true) : property.GetSetMethod(true);
            return m==null ? new TraceTargetKeyResult {Code="TRACER_ACCESSOR_MISSING"} : GetTargetKey(m);
        }
        internal static TraceTargetCheck Failure(string code,string reason,string resolution="Invalid", params string[] candidates) =>
            new TraceTargetCheck {Code=code,Reason=reason,Resolution=resolution,Candidates=candidates.Distinct().OrderBy(k=>k,StringComparer.Ordinal).Take(5).ToArray()};
        internal static TraceTargetCheck Resolve(string key)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length>1024 || key!=key.Trim()) return Failure("TRACER_TARGET_INVALID","目标为空、过长或含首尾空格。");
            int sep=key.IndexOf(':');
            if(sep<0) return new TraceTargetCheck {CanonicalKey=key,Resolution="Point"};
            string kind=key.Substring(0,sep);int slash=key.IndexOf('/',sep+1), delim=key.IndexOf("::",StringComparison.Ordinal);
            if ((kind!="method" && kind!="get" && kind!="set") || slash<=sep+1 || delim<=slash+1 || delim+2>=key.Length)
                return Failure("TRACER_TARGET_INVALID","请使用精确的 method:/get:/set: 选择器。");
            string asm=key.Substring(sep+1,slash-sep-1),typeName=key.Substring(slash+1,delim-slash-1),member=key.Substring(delim+2);
            // Assembly.GetType must not resolve assembly-qualified generic arguments or invoke assembly loaders.
            if(typeName.Any(c => !(char.IsLetterOrDigit(c) || c=='.' || c=='_' || c=='+' || c=='`')) || asm.Any(c=>char.IsControl(c) || c==','))
                return Failure("TRACER_TARGET_INVALID", "声明类型必须是已加载程序集中的精确类型名。");
            var matches=AppDomain.CurrentDomain.GetAssemblies().Where(a=>!a.IsDynamic && a.GetName().Name==asm).Select(a=>a.GetType(typeName,false,false)).Where(t=>t!=null).ToArray();
            if(matches.Length!=1)return Failure(matches.Length==0?"TRACER_TYPE_NOT_FOUND":"TRACER_TARGET_AMBIGUOUS",typeName,matches.Length==0?"NotFound":"Ambiguous");
            var type=matches[0]; string name=member.Split('(','[')[0]; var candidates=new List<string>(); var found=new List<MethodInfo>(); bool missing=false;
            if(kind=="method")foreach(var m in type.GetMethods(Declared).Where(m=>m.Name==name)) {candidates.Add(Canonical(m));if(MethodKey(m)==key)found.Add(m);}
            if(kind!="method")foreach(var p in type.GetProperties(Declared).Where(p=>p.Name==name)) {
                var g=p.GetGetMethod(true);var s=p.GetSetMethod(true);if(g!=null)candidates.Add(PropertyKey(p,true));if(s!=null)candidates.Add(PropertyKey(p,false));
                if(PropertyKey(p,kind=="get")==key){var m=kind=="get"?g:s;if(m!=null)found.Add(m);else missing=true;}}
            if(found.Count==0 && !missing && candidates.Distinct().Count()>1 && member==name)
                return Failure("TRACER_TARGET_AMBIGUOUS", "请指定精确参数或索引类型："+member,"Ambiguous",candidates.ToArray());
            if(found.Count!=1)return Failure(missing?"TRACER_ACCESSOR_MISSING":found.Count>1?"TRACER_TARGET_AMBIGUOUS":"TRACER_TARGET_NOT_FOUND",member,found.Count>1?"Ambiguous":"NotFound",candidates.ToArray());
            return new TraceTargetCheck {CanonicalKey=Canonical(found[0]),Resolution="Unique",Members=found.ToArray()};
        }
        public static TraceTargetCheck ValidateTarget(string target)
        {
            var backend=FlowMethodTimingBackend.Current;
            return backend==null ? Failure("TRACER_BACKEND_UNAVAILABLE","未加载当前 Editor 的 Tracer 后端。") : backend.CheckTrace(target);
        }
    }
}
