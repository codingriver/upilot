// -----------------------------------------------------------------------
// UPilot Editor - https://github.com/codingriver/upilot
// SPDX-License-Identifier: MIT
// -----------------------------------------------------------------------
// Unity 6000.4 introduced the 64-bit EntityId conversion API.
// EntityIdToObject is used when present, with a scan fallback for earlier Unity 6 builds.
// Unity 6000.3 and earlier: preserve the full int instance ID bit pattern.

using UnityEditor;
using UnityEngine;

namespace CodingRiver.UPilot
{
    public static class UPilotEntityIds
    {
        private static bool _debugLogsEnabled = EditorPrefs.GetBool(UPilotPreferences.EntityIdLogsKey, false);

        /// <summary>是否记录对象 ID 转换日志；默认关闭，按当前项目保存。</summary>
        public static bool DebugLogsEnabled
        {
            get => _debugLogsEnabled;
            set
            {
                _debugLogsEnabled = value;
                EditorPrefs.SetBool(UPilotPreferences.EntityIdLogsKey, value);
            }
        }

        internal static void ApplyVerifiedDebugLogs(bool enabled)
        {
            _debugLogsEnabled = enabled;
        }

#if UNITY_6000_4_OR_NEWER
        public static Object ObjectFromWireId(ulong wireId)
        {
            if (wireId == 0UL) return null;
            var entityId = EntityId.FromULong(wireId);
            var method = typeof(EditorUtility).GetMethod("EntityIdToObject", new[] { typeof(EntityId) });
            if (method != null) return method.Invoke(null, new object[] { entityId }) as Object;
            foreach (var candidate in Resources.FindObjectsOfTypeAll<Object>())
                if (candidate != null && ToWireId(candidate) == wireId) return candidate;
            return null;
        }

        public static ulong ToWireId(Object o)
        {
            var id = o != null ? EntityId.ToULong(o.GetEntityId()) : 0UL;
            if (_debugLogsEnabled)
                Logger.Log("EntityIds", $"ToWireId: {o?.name} -> {id}");
            return id;
        }

        public static GameObject GameObjectFromWireId(ulong wireId)
        {
            if (wireId == 0UL)
            {
                return null;
            }

            var entityId = EntityId.FromULong(wireId);
            var entityIdToObject = typeof(EditorUtility).GetMethod("EntityIdToObject", new[] { typeof(EntityId) });
            var go = entityIdToObject != null
                ? entityIdToObject.Invoke(null, new object[] { entityId }) as GameObject
                : null;
            if (go == null)
            {
                foreach (var candidate in Resources.FindObjectsOfTypeAll<GameObject>())
                {
                    if (candidate != null && ToWireId(candidate) == wireId)
                    {
                        go = candidate;
                        break;
                    }
                }
            }
            if (_debugLogsEnabled)
                Logger.Log("EntityIds", $"GameObjectFromWireId: {wireId} -> {go?.name}");
            return go;
        }
#else
        public static Object ObjectFromWireId(ulong wireId)
        {
            if (wireId == 0UL) return null;
#if UNITY_6000_3_OR_NEWER
            return EditorUtility.EntityIdToObject((EntityId)unchecked((int)(uint)wireId));
#else
            return EditorUtility.InstanceIDToObject(unchecked((int)(uint)wireId));
#endif
        }

        public static ulong ToWireId(Object o)
        {
            var id = o != null ? (ulong)(uint)o.GetInstanceID() : 0UL;
            if (_debugLogsEnabled)
                Logger.Log("EntityIds", $"ToWireId: {o?.name} -> {id}");
            return id;
        }

        public static GameObject GameObjectFromWireId(ulong wireId)
        {
            if (wireId == 0UL)
            {
                return null;
            }

            var go = ObjectFromWireId(wireId) as GameObject;
            if (_debugLogsEnabled)
                Logger.Log("EntityIds", $"GameObjectFromWireId: {wireId} -> {go?.name}");
            return go;
        }
#endif
    }
}
