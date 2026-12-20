using System;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Flow
{
    public sealed partial class FlowManagementWindow : IHasCustomMenu
    {
        public void AddItemsToMenu(GenericMenu menu) => menu.AddItem(new GUIContent("追踪点 / 选择或校验精确 key"),false,FlowTraceTargetPicker.Open);
    }
    internal sealed class FlowTraceTargetPicker : EditorWindow
    {
        string _key="", _status="", _type="";
        MonoScript _script;
        string[] _choices=Array.Empty<string>(); int _index;
        internal static void Open() => GetWindow<FlowTraceTargetPicker>(false,"追踪目标");
        void OnGUI()
        {
            EditorGUI.BeginChangeCheck();_script=(MonoScript)EditorGUILayout.ObjectField("项目脚本",_script,typeof(MonoScript),false);
            if(EditorGUI.EndChangeCheck() && _script?.GetClass() is Type t) _type=t.Assembly.GetName().Name+"/"+t.FullName;
            EditorGUI.BeginChangeCheck();_type=EditorGUILayout.TextField("程序集/类型全名",_type);
            if(EditorGUI.EndChangeCheck()){_choices=Array.Empty<string>();_status="";}
            if(GUILayout.Button("列出声明的成员")){
                _choices=Array.Empty<string>(); _index=0;var parts=_type.Split('/');
                var types=parts.Length!=2?Array.Empty<Type>():AppDomain.CurrentDomain.GetAssemblies().Where(a=>!a.IsDynamic && a.GetName().Name==parts[0]).Select(a=>a.GetType(parts[1],false)).Where(x=>x!=null).ToArray();
                if(types.Length==1)_choices=types[0].GetMethods(BindingFlags.DeclaredOnly|BindingFlags.Static|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic).Select(FlowTraceTargets.GetTargetKey).Where(x=>x.Ok).Select(x=>x.CanonicalKey).Distinct().OrderBy(x=>x,StringComparer.Ordinal).ToArray();
                _status="可表示的成员："+_choices.Length;if(_choices.Length>0)_key=_choices[0];
            }
            if(_choices.Length>0){EditorGUI.BeginChangeCheck();_index=EditorGUILayout.Popup("方法 / get / set",_index,_choices);if(EditorGUI.EndChangeCheck()){_key=_choices[_index];_status="";}}
            EditorGUI.BeginChangeCheck();_key=EditorGUILayout.TextField("target",_key);if(EditorGUI.EndChangeCheck())_status="";
            if(GUILayout.Button("校验并复制规范 key")) {var r=FlowTraceTargets.ValidateTarget(_key);_status=r.Resolution+" / "+r.Support+"  "+r.Code+"  "+r.Reason+"  "+string.Join("; ",r.Candidates);if(r.Eligible)EditorGUIUtility.systemCopyBuffer=r.CanonicalKey;}
            EditorGUILayout.HelpBox(_status.Length==0?"此窗口不安装 Hook 或执行访问器。":_status,MessageType.Info);
        }
    }
}
