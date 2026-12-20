using UnityEditor;
using UnityEngine;
namespace CodingRiver.UPilot {
internal static class FastCaptureObjectIds {
    internal static ulong ToWireId(Object value) {
#if UNITY_6000_4_OR_NEWER
        return value == null ? 0UL : EntityId.ToULong(value.GetEntityId());
#else
        return value == null ? 0UL : (ulong)(uint)value.GetInstanceID();
#endif
    }
    internal static Object ObjectFromWireId(ulong id) {
        if(id==0) return null;
#if UNITY_6000_4_OR_NEWER
        var method=typeof(EditorUtility).GetMethod("EntityIdToObject",new[]{typeof(EntityId)});
        if(method!=null) return method.Invoke(null,new object[]{EntityId.FromULong(id)}) as Object;
        foreach(var item in Resources.FindObjectsOfTypeAll<Object>()) if(ToWireId(item)==id) return item;
        return null;
#elif UNITY_6000_3_OR_NEWER
        return EditorUtility.EntityIdToObject((EntityId)unchecked((int)(uint)id));
#else
        return EditorUtility.InstanceIDToObject(unchecked((int)(uint)id));
#endif
    }
}}
