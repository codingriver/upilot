// SPDX-License-Identifier: MIT
using System;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot.Rendering
{
    [Serializable] public sealed class FrameDebuggerSupport
    {
        public string version, reason;
        public bool supported, locallySupported, enabled;
    }

    // The 2022.3 and 6000.3 Editor APIs share these signatures. Probe the running
    // assembly, never pass Unity internal objects across the plugin boundary.
    internal sealed class FrameDebuggerAdapter
    {
        const BindingFlags All = BindingFlags.Public | BindingFlags.NonPublic;
        const BindingFlags Static = All | BindingFlags.Static;
        const BindingFlags Instance = All | BindingFlags.Instance;
        readonly Type windowType, dataType;
        readonly MethodInfo open, toggle, change, events, name, read;
        readonly PropertyInfo limit, hash, count, local, connected;
        readonly FieldInfo attach, kind, vertices, indices, draws, shader;

        public FrameDebuggerAdapter()
        {
            var assembly = typeof(EditorWindow).Assembly;
            Type Require(string type) => assembly.GetType(type, true);
            const string prefix = "UnityEditorInternal.FrameDebuggerInternal.";
            windowType = Require("UnityEditor.FrameDebuggerWindow");
            var utility = Require(prefix + "FrameDebuggerUtility");
            dataType = Require(prefix + "FrameDebuggerEventData");
            MethodInfo Method(Type type, string member, BindingFlags flags, params Type[] args) =>
                type.GetMethod(member, flags, null, args, null) ?? throw new MissingMethodException(type.FullName, member);
            FieldInfo Field(Type type, string field) => type.GetField(field, Instance)
                ?? throw new MissingFieldException(type.FullName, field);
            PropertyInfo Property(string member) => utility.GetProperty(member, Static)
                ?? throw new MissingMemberException(utility.FullName, member);

            open = Method(windowType, "OpenWindow", Static);
            toggle = Method(windowType, "ToggleFrameDebuggerEnabled", Instance);
            change = Method(windowType, "ChangeFrameEventLimit", Instance, typeof(int));
            attach = Field(windowType, "m_AttachToPlayerState");
            connected = attach.FieldType.GetProperty("connectedToTarget", Instance)
                ?? throw new MissingMemberException(attach.FieldType.FullName, "connectedToTarget");
            events = Method(utility, "GetFrameEvents", Static);
            name = Method(utility, "GetFrameEventInfoName", Static, typeof(int));
            read = Method(utility, "GetFrameEventData", Static, typeof(int), dataType);
            if (read.ReturnType != typeof(bool) || !events.ReturnType.IsArray)
                throw new NotSupportedException("Unexpected Frame Debugger event signatures.");
            count = Property("count");
            limit = Property("limit");
            hash = Property("eventsHash");
            local = Property("locallySupported");
            kind = Field(events.ReturnType.GetElementType(), "m_Type");
            vertices = Field(dataType, "m_VertexCount");
            indices = Field(dataType, "m_IndexCount");
            draws = Field(dataType, "m_DrawCallCount");
            shader = Field(dataType, "m_RealShaderName");
        }

        public bool Local => (bool)local.GetValue(null);
        public int Count => (int)count.GetValue(null);
        public int Selected => (int)limit.GetValue(null) - 1;
        public int Hash => (int)hash.GetValue(null);
        public EditorWindow[] Windows() => Resources.FindObjectsOfTypeAll(windowType).Cast<EditorWindow>().ToArray();
        public EditorWindow Open() => (EditorWindow)open.Invoke(null, null);
        public bool IsEditor(EditorWindow window) => connected.GetValue(attach.GetValue(window))?.ToString() == "Editor";
        public void Toggle(EditorWindow window) => toggle.Invoke(window, null);
        public void Select(EditorWindow window, int index) => change.Invoke(window, new object[] { index + 1 });
        public Array Events() => (Array)events.Invoke(null, null);
        public FrameEventRow Row(Array source, int index) => new FrameEventRow {
            eventIndex = index, eventType = kind.GetValue(source.GetValue(index)).ToString(),
            eventPath = (string)name.Invoke(null, new object[] { index }) ?? "" };

        public FrameEventDetails Details(int index)
        {
            var data = Activator.CreateInstance(dataType, true);
            if (Selected != index || !(bool)read.Invoke(null, new[] { (object)index, data }) || Selected != index)
                return new FrameEventDetails { eventIndex = index, reason = "EVENT_DATA_UNAVAILABLE" };
            return new FrameEventDetails {
                eventIndex = index, detailsAvailable = true, vertexCount = (int)vertices.GetValue(data),
                indexCount = (int)indices.GetValue(data), drawCallCount = (int)draws.GetValue(data),
                shaderName = (string)shader.GetValue(data) };
        }
    }
}
