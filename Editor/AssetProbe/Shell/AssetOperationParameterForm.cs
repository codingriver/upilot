using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace Codingriver.AssetProbe.Editor
{
    /// <summary>Field-only editor for an explicitly registered serializable parameter DTO.</summary>
    public sealed class AssetOperationParameterForm
    {
        private string operationId;
        private readonly Dictionary<string, UnityEngine.Object> pickers = new Dictionary<string, UnityEngine.Object>();
        public void Clear() => pickers.Clear();
        public void Draw(object parameters, string operationId = "")
        {
            this.operationId = operationId;
            DrawFields(parameters, "parameters", 0);
        }
        private void DrawFields(object target, string key, int depth)
        {
            if (depth > 6) { EditorGUILayout.HelpBox("参数层级较深，请使用注册的专用编辑入口。", MessageType.Info); return; }
            if (target is AssetObjectReference reference)
            {
                pickers.TryGetValue(key, out var previous);
                var selected = EditorGUILayout.ObjectField("资源", previous, typeof(UnityEngine.Object), false);
                if (selected != previous)
                {
                    pickers[key] = selected;
                    var identity = selected ? AssetOperationAssets.Reference(selected) : null;
                    reference.guid = identity?.guid; reference.localFileId = identity?.localFileId;
                }
            }
            if (target is SpriteAssetReference spriteReference)
            {
                pickers.TryGetValue(key, out var previous);
                var selected = EditorGUILayout.ObjectField("Sprite", previous, typeof(Sprite), false);
                if (selected != previous)
                {
                    pickers[key] = selected;
                    var identity = selected ? AssetOperationAssets.Reference(selected) : null;
                    spriteReference.guid = identity?.guid; spriteReference.localFileId = identity?.localFileId;
                }
            }
            foreach (var field in target.GetType().GetFields(BindingFlags.Public | BindingFlags.Instance))
            {
                string label = ObjectNames.NicifyVariableName(field.Name), path = key + "." + field.Name;
                object value = field.GetValue(target); Type type = field.FieldType;
                if (type == typeof(string))
                {
                    field.SetValue(target, EditorGUILayout.TextField(label, value as string ?? ""));
                    if (field.Name == "objectId")
                    {
                        var selected = EditorGUILayout.ObjectField("选择目标对象/组件", null, typeof(UnityEngine.Object), true);
                        if (selected)
                        {
                            if (selected is GameObject go && operationId == "tilemap_replace") selected = go.GetComponent("UnityEngine.Tilemaps.Tilemap");
                            if (selected is GameObject selectableGo && operationId == "selectable_sprite_replace") selected = selectableGo.GetComponent("UnityEngine.UI.Selectable");
                            if (selected) field.SetValue(target, GlobalObjectId.GetGlobalObjectIdSlow(selected).ToString());
                        }
                    }
                    if (field.Name == "assetPath")
                    {
                        var selected = EditorGUILayout.ObjectField("选择资源路径", null, typeof(UnityEngine.Object), false);
                        if (selected) field.SetValue(target, AssetDatabase.GetAssetPath(selected));
                    }
                }
                else if (type == typeof(bool)) field.SetValue(target, EditorGUILayout.Toggle(label, (bool)value));
                else if (type == typeof(int)) field.SetValue(target, EditorGUILayout.IntField(label, (int)value));
                else if (type == typeof(float)) field.SetValue(target, EditorGUILayout.FloatField(label, (float)value));
                else if (type == typeof(double)) field.SetValue(target, EditorGUILayout.DoubleField(label, (double)value));
                else if (type == typeof(Vector3Int)) field.SetValue(target, EditorGUILayout.Vector3IntField(label, (Vector3Int)value));
                else if (type.IsEnum) field.SetValue(target, EditorGUILayout.EnumPopup(label, (Enum)value));
                else if (type.IsArray)
                {
                    if (field.Name == "selectedItemIds")
                    {
                        bool wasExplicit = value != null;
                        bool explicitSelection = EditorGUILayout.Toggle("显式指定结果项（关闭时选择全部）", wasExplicit);
                        if (!explicitSelection) { if (wasExplicit) field.SetValue(target, null); continue; }
                        if (!wasExplicit) { value = Array.CreateInstance(type.GetElementType(), 0); field.SetValue(target, value); }
                    }
                    Type element = type.GetElementType(); var array = value as Array ?? Array.CreateInstance(element, 0);
                    bool arrayChanged = false;
                    using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                    {
                        EditorGUILayout.LabelField(label + " (" + array.Length + ")", EditorStyles.boldLabel);
                        int remove = -1;
                        for (int index = 0; index < array.Length; index++)
                            using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox))
                            {
                                using (new EditorGUILayout.HorizontalScope())
                                {
                                    EditorGUILayout.LabelField((index + 1).ToString());
                                    if (GUILayout.Button("移除", GUILayout.Width(55))) remove = index;
                                }
                                if (element == typeof(string)) array.SetValue(EditorGUILayout.TextField((string)array.GetValue(index) ?? ""), index);
                                else if (element == typeof(Vector3Int)) array.SetValue(EditorGUILayout.Vector3IntField("格子", (Vector3Int)array.GetValue(index)), index);
                                else { object item = array.GetValue(index) ?? Activator.CreateInstance(element); DrawFields(item, path + "[" + index + "]", depth + 1); array.SetValue(item, index); }
                            }
                        bool add = GUILayout.Button("添加 " + label);
                        if (remove >= 0 || add)
                        {
                            var next = Array.CreateInstance(element, array.Length + (add ? 1 : -1)); int j = 0;
                            for (int i = 0; i < array.Length; i++) if (i != remove) next.SetValue(array.GetValue(i), j++);
                            if (add) next.SetValue(element == typeof(string) ? "" : Activator.CreateInstance(element), next.Length - 1);
                            array = next; GUI.changed = true;
                            arrayChanged = true;
                        }
                    }
                    if (value != null || arrayChanged) field.SetValue(target, array);
                }
                else if (type.IsClass || type.IsValueType)
                {
                    if (value == null && type.GetConstructor(Type.EmptyTypes) == null) continue;
                    value = value ?? Activator.CreateInstance(type);
                    using (new EditorGUILayout.VerticalScope(EditorStyles.helpBox)) { EditorGUILayout.LabelField(label, EditorStyles.boldLabel); DrawFields(value, path, depth + 1); }
                    field.SetValue(target, value);
                }
            }
        }
    }
}

