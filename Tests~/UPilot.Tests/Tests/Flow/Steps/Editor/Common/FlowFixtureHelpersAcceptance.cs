// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using CodingRiver.UPilot.Acceptance;
using CodingRiver.UPilot.Flow;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace CodingRiver.UPilot.Tests.Flow
{
    [FlowStep("acceptance.imgui_prepare_demo", Subtitle = "重置共用 IMGUI 测试页")]
    public sealed class ImguiPrepareDemoCaseStep : FlowObjectStepBase
    {
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var window = FlowStepServices.Current.ResolveReadyFlowUiHost(phase.RunId, phase.InstanceId, phase.ContextJson)
                as UPilotEditorAutomationImguiWindow;
            if (window == null)
                throw new FlowStepException("EDITOR_FIXTURE_TARGET_INVALID", "The current fixture is not the IMGUI test window.");

            window.PrepareDemoCase();
            Succeed();
        }
    }

    [FlowStep("upilot.acceptance.editor_fixture_target", Subtitle = "设置当前编辑器夹具标题")]
    public sealed class EditorFixtureTargetStep : FlowObjectStepBase
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("windowTitle", required: true);

        protected override void Begin(FlowCommittedPhase phase, FlowStepContext context)
        {
            var window = FlowStepServices.Current.ResolveReadyFlowUiHost(phase.RunId, phase.InstanceId, phase.ContextJson)
                as UPilotEditorAutomationToolkitWindow;
            if (window == null)
                throw new FlowStepException("EDITOR_FIXTURE_TARGET_INVALID", "The current fixture is not the UI Toolkit test window.");

            string title = context.Arguments.String("windowTitle");
            if (Resources.FindObjectsOfTypeAll<UPilotEditorAutomationToolkitWindow>()
                .Any(other => other != window && other.titleContent.text == title))
                throw new FlowStepException("WINDOW_AMBIGUOUS", "Another UI Toolkit test window already uses the suite title.");

            window.SetFixtureTitle(title);
            Succeed();
        }
    }

    [FlowStep("acceptance.fixture_helpers", Subtitle = "公共夹具的资源、冲突和还原契约")]
    public sealed class FlowFixtureHelpersAcceptance : FlowObjectStepBase
    {
        private FlowFixtureScope _scope;
        private GameObject _root, _contents;
        private string _prefab;
        private Hash128 _hash;
        protected override bool OwnsTransientResource => true;
        protected override string[] AllowedModes => new[] { "edit" };
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("scenario", required: true).String("workspace", "");
        protected override FlowArgumentSchema Outputs => new FlowArgumentSchema().Boolean("passed", required: true);
        private static void Check(bool c, string why) { if (!c) throw new FlowStepException("FIXTURE_ACCEPTANCE_FAILED", why); }
        private static T Throws<T>(Action action) where T : Exception
        { try { action(); } catch (T ex) { return ex; } throw new InvalidOperationException("Expected " + typeof(T).Name); }
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext c)
        {
            _scope = FlowFixtureScope.ForStep(phase);
            string scenario = c.Arguments.String("scenario");
            switch (scenario)
            {
                case "cleanup": CheckCleanup(); break;
                case "preview": CheckPreview(); break;
                case "override": CheckOverrides(); break;
                case "prefab": CheckPrefab(c.Arguments.String("workspace")); break;
                case "editor": CheckEditor(c.Case.ActivationId); break;
                case "partial": _root = FlowPreviewScene.Open(_scope).CreateRoot("partial"); throw new FlowStepException("FIXTURE_EXPECTED_PARTIAL", "Intentional failure after acquisition");
                default: throw new ArgumentException(scenario);
            }
            c.PublishOutput("passed", true); Succeed();
        }
        private sealed class Subscription : IDisposable { internal int Calls; public void Dispose() { Calls++; } }
        private void CheckCleanup()
        {
            Throws<InvalidOperationException>(() => _scope.Dispose());
            var local = FlowFixtureScope.OpenLocal(); var events = new List<int>(); var sub = new Subscription();
            local.TrackDisposable("subscription", sub, () => sub.Calls == 1);
            local.Defer("bad readback", () => events.Add(1), () => false);
            local.Defer("throws", () => { events.Add(2); throw new FormatException("release-fault"); }, () => true);
            var error = Throws<AggregateException>(local.Dispose);
            Check(ReferenceEquals(error, Throws<AggregateException>(local.Dispose)) && error.InnerExceptions.Count == 2 && sub.Calls == 1
                && events.SequenceEqual(new[]{2,1}) && local.Unresolved.SequenceEqual(new[]{"throws","bad readback"}), "LIFO, verified readback, sticky failure and subsequent independent releases");
            var both=Throws<AggregateException>(() => FlowFixtureScope.UseLocal<int>(s => {s.Defer("failed", () => {}, () => false); throw new FormatException("body-fault");}));
            Check(both.InnerExceptions[0] is FormatException && both.InnerExceptions[1] is AggregateException, "Preserve body and cleanup errors");
        }
        private void CheckPreview()
        {
            var active = SceneManager.GetActiveScene(); var p = FlowPreviewScene.Open(_scope);
            _root = p.CreateRoot("owned", false); var other = p.CreateRoot("owned", true);
            Check(_root != other && !_root.activeSelf && other.activeSelf && _root.scene == other.scene && EditorSceneManager.IsPreviewScene(_root.scene) && SceneManager.GetActiveScene()==active, "preview isolation");
            var child=p.CreateChild(_root,"child",false); Check(child.transform.parent==_root.transform && !child.activeSelf && child.scene==_root.scene,"owned inactive child");
            var peer=FlowPreviewScene.Open(_scope).CreateRoot("peer"); Throws<InvalidOperationException>(()=>p.CreateChild(peer,"not ours"));
            var a = FlowPreviewScene.CreateTransientAsset<FlowFixtureProbeAsset>(_scope);
            var shader = Shader.Find("Hidden/InternalErrorShader"); var material = FlowPreviewScene.CreateMaterial(_scope, shader);
            Check(a != null && !EditorUtility.IsPersistent(a) && material.shader == shader, "transient factories");
            // Synthetic conflicting scene belongs entirely to this test. The helper must not destroy its foreign root.
            var local=FlowFixtureScope.OpenLocal(); var scene=FlowPreviewScene.Open(local).CreateRoot("inner").scene; var foreign=new GameObject("borrowed");
            try { SceneManager.MoveGameObjectToScene(foreign,scene); Throws<AggregateException>(local.Dispose); Check(foreign!=null && scene.IsValid(),"borrowed root destroyed"); }
            finally { if (foreign!=null) Object.DestroyImmediate(foreign); if (scene.IsValid()) EditorSceneManager.ClosePreviewScene(scene); }
        }
        private static void CheckOverrides()
        {
            var original = new[]{1,2}; var applied = new[]{3,4}; int[] current = original; string target="first";
            var s=FlowFixtureScope.OpenLocal(); FlowStateOverride<int[]>.Set(s,"array",()=>target,()=>current,v=>current=v,applied,v=>(int[])v.Clone(),(a,b)=>a.SequenceEqual(b));
            original[0]=8; applied[0]=9; s.Dispose(); s.Dispose(); Check(current.SequenceEqual(new[]{1,2}),"detached original/applied arrays");
            s=FlowFixtureScope.OpenLocal(); FlowStateOverride<int[]>.Set(s,"array",()=>target,()=>current,v=>current=v,new[]{4},v=>(int[])v.Clone(),(a,b)=>a.SequenceEqual(b));
            current=new[]{17}; Throws<AggregateException>(s.Dispose); Check(current[0]==17,"third-party value overwritten");
            var receipt=FlowStateOverride.Prepare("owner","target",null,FlowJsonValue.Null); var restored=FlowStateOverride.FromRecord(FlowAuthoringServices.ParseValue(receipt.Record.ToJson()));
            FlowJsonValue v0=null; int writes=0; Action<FlowJsonValue> write=v=>{writes++; v0=v;};
            restored.Apply("owner","target",()=>v0,write); Check(v0!=null && v0.IsNull,"present null and missing conflated");
            Throws<InvalidOperationException>(()=>restored.Restore("other","target",()=>v0,write)); Throws<InvalidOperationException>(()=>restored.Restore("owner","replacement",()=>v0,write));
            restored.Restore("owner","target",()=>v0,write); restored.Restore("owner","target",()=>v0,write); Check(v0==null && writes==2,"idempotent restore");
            Throws<FormatException>(()=>FlowStateOverride.FromRecord(receipt.Record.Without("before")));
        }
        private void CheckPrefab(string workspace)
        {
            string abs=Path.GetFullPath(workspace).Replace('\\','/'), allowed=Path.GetFullPath("Assets/__UPilotFlowWorkspaces").Replace('\\','/')+"/";
            Check(abs.StartsWith(allowed,StringComparison.OrdinalIgnoreCase) && Guid.TryParseExact(abs.Substring(allowed.Length),"N",out _),"original imported workspace required");
            _prefab="Assets/__UPilotFlowWorkspaces/"+abs.Substring(allowed.Length)+"/fixture.prefab";
            Check(!File.Exists(_prefab) && !File.Exists(_prefab+".meta"),"do not overwrite an existing prefab");
            _root=FlowPreviewScene.Open(_scope).CreateRoot("fixture"); Check(PrefabUtility.SaveAsPrefabAsset(_root,_prefab)!=null,"save test-owned source");
            _hash=AssetDatabase.GetAssetDependencyHash(_prefab);
            _contents=FlowPrefabContents.Load(_scope,_prefab); _contents.name="working copy";
            Check(AssetDatabase.LoadAssetAtPath<GameObject>(_prefab).name!="working copy", "editing the loaded copy changed the source");
            Throws<ArgumentException>(()=>FlowPrefabContents.Load(_scope,"Assets/../fixture.prefab"));
        }
        private void CheckEditor(string id)
        {
            string key="UPilot.FixtureAcceptance."+id; var outer=_scope; var preview=FlowPreviewScene.Open(outer); var a=preview.CreateRoot("A"); var b=preview.CreateRoot("B");
            FlowEditorState.SetSelection(outer,new Object[]{a,b},b);
            FlowFixtureScope.UseLocal(s=> { FlowEditorState.SetSelection(s,new Object[]{a},a); return 0; });
            Check(Selection.activeObject==b && Selection.objects.Length==2 && Selection.objects.Contains(a),"restore exact multi-selection and active");
            Tool saved=Tools.current; FlowFixtureScope.UseLocal(s=>{ FlowEditorState.SetTool(s,saved==Tool.Move?Tool.Rotate:Tool.Move); return 0; }); Check(Tools.current==saved,"restore current tool");
            string[] suffix={".s",".i",".b",".f"}; Check(suffix.All(x=>!EditorPrefs.HasKey(key+x)),"unique pref keys required");
            try
            {
                FlowFixtureScope.UseLocal(s=>{FlowEditorState.SetPreference(s,key+".s",""); FlowEditorState.SetPreference(s,key+".i",12);
                    FlowEditorState.SetPreference(s,key+".b",true); FlowEditorState.SetPreference(s,key+".f",1.5f);
                    Check(EditorPrefs.HasKey(key+".s") && EditorPrefs.GetString(key+".s")=="" && EditorPrefs.GetInt(key+".i")==12 && EditorPrefs.GetBool(key+".b") && EditorPrefs.GetFloat(key+".f")==1.5f,"typed preference overrides");return 0;});
                Check(suffix.All(x=>!EditorPrefs.HasKey(key+x)),"missing is not a default value");
                EditorPrefs.SetString(key+".s",""); var l=FlowFixtureScope.OpenLocal(); FlowEditorState.SetPreference(l,key+".s","test"); EditorPrefs.SetString(key+".s","external");
                Throws<AggregateException>(l.Dispose); Check(EditorPrefs.GetString(key+".s")=="external","do not overwrite a third-party edit");
            }
            finally { foreach(string x in suffix) EditorPrefs.DeleteKey(key+x); }
        }
        protected override void Release(FlowCommittedPhase phase)
        {
            _scope?.ReleaseAndVerify(phase);
            Check(_root==null && _contents==null, "owned objects survived cleanup");
            if (_prefab!=null) Check(AssetDatabase.GetAssetDependencyHash(_prefab)==_hash && AssetDatabase.LoadAssetAtPath<GameObject>(_prefab)!=null,"source prefab changed/deleted at unload");
        }
    }

    [FlowStep("acceptance.fixture_receipt", Subtitle = "跨 Step 原值凭据与域边界")]
    public sealed class FlowFixtureReceiptAcceptance : FlowObjectStepBase
    {
        protected override FlowArgumentSchema Arguments => new FlowArgumentSchema().String("action",required:true);
        protected override void Begin(FlowCommittedPhase phase, FlowStepContext c)
        {
            var state=c.Case.State; string owner=FlowFixtureIdentity.ForCase(c.Case), key="UPilot.FixtureReceipt."+c.Case.ActivationId;
            FlowJsonValue Read()=>EditorPrefs.HasKey(key)?FlowJsonValue.From(EditorPrefs.GetString(key)):null;
            void Write(FlowJsonValue v) { if(v==null) EditorPrefs.DeleteKey(key); else EditorPrefs.SetString(key,v.String()); }
            switch(c.Arguments.String("action"))
            {
                case "prepare":
                    if(Read()!=null) throw new InvalidOperationException("Fixture key already exists");
                    state.Set("pref",FlowStateOverride.Prepare(owner,key,null,FlowJsonValue.From("applied")).Record);
                    state.Set("live",FlowStateOverride.Prepare(owner,FlowFixtureIdentity.Of(typeof(FlowFixtureReceiptAcceptance)),null,FlowJsonValue.Null).Record); break;
                case "apply": FlowStateOverride.FromRecord(state.Get("pref")).Apply(owner,key,Read,Write); break;
                case "lost":
                    var old=FlowStateOverride.FromRecord(state.Get("live")); var now=FlowFixtureIdentity.Of(typeof(FlowFixtureReceiptAcceptance));
                    if(old.Target==now) throw new InvalidOperationException("Actual Domain Reload was not observed");
                    bool rejected=false;try { old.Restore(owner,now,()=>throw new Exception("foreign read"),v=>throw new Exception("foreign write")); } catch(InvalidOperationException) { rejected=true; }
                    if (!rejected || Read()?.String()!="applied") throw new InvalidOperationException("Wrong target accepted or original preference missing"); break;
                case "restore": if(state.Contains("pref")) FlowStateOverride.FromRecord(state.Get("pref")).Restore(owner,key,Read,Write);
                    if(EditorPrefs.HasKey(key)) throw new InvalidOperationException("Preference not restored"); break;
                default: throw new ArgumentException("Unknown receipt action");
            }
            Succeed();
        }
    }
}

