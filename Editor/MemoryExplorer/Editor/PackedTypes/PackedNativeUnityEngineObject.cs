//
// Heap Explorer for Unity. Copyright (c) 2019-2020 Peter Schraut (www.console-dev.de). See LICENSE.md
// https://github.com/pschraut/UnityHeapExplorer/
//
using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using System;


namespace CodingRiver.UPilot.MemoryExplorer
{
    [Serializable]
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
    public struct PackedNativeUnityEngineObject
    {
        // The memory address of the native C++ object. This matches the "m_CachedPtr" field of UnityEngine.Object.
        public System.Int64 nativeObjectAddress;

        // InstanceId of this object.
        public System.Int32 instanceId;

        // Size in bytes of this object.
        public System.Int64 size;

        // The index used to obtain the native C++ type description from the PackedMemorySnapshot.nativeTypes array.
        public System.Int32 nativeTypesArrayIndex;

        // The index of this element in the PackedMemorySnapshot.nativeObjects array.
        [NonSerialized]
        public System.Int32 nativeObjectsArrayIndex;

        // The index of the C# counter-part in the PackedMemorySnapshot.managedObjects array or -1 if no C# object exists.
        [NonSerialized]
        public System.Int32 managedObjectsArrayIndex;

        // The hideFlags this native object has.
        public HideFlags hideFlags;

        // Name of this object.
        public System.String name;

        // Is this object persistent? (Assets are persistent, objects stored in scenes are persistent, dynamically created objects are not)
        public System.Boolean isPersistent;

        // Has this object has been marked as DontDestroyOnLoad?
        public System.Boolean isDontDestroyOnLoad;

        // Is this native object an internal Unity manager object?
        public System.Boolean isManager;

        const System.Int32 k_Version = 1;

        public static void Write(System.IO.BinaryWriter writer, PackedNativeUnityEngineObject[] value, bool wideSizes = false)
        {
            writer.Write(wideSizes ? 2 : k_Version);
            writer.Write(value.Length);

            for (int n = 0, nend = value.Length; n < nend; ++n)
            {
                writer.Write(value[n].isPersistent);
                writer.Write(value[n].isDontDestroyOnLoad);
                writer.Write(value[n].isManager);
                writer.Write(value[n].name);
                writer.Write(value[n].instanceId);
                if (wideSizes) writer.Write(value[n].size);
                else writer.Write(checked((int)value[n].size)); // Legacy v1 stores Int32; never truncate.
                writer.Write(value[n].nativeTypesArrayIndex);
                writer.Write((System.Int32)value[n].hideFlags);
                writer.Write(value[n].nativeObjectAddress);
            }
        }

        public static void Read(System.IO.BinaryReader reader, out PackedNativeUnityEngineObject[] value, out string stateString)
        {
            value = new PackedNativeUnityEngineObject[0];
            stateString = "";

            var version = ((BoundedSnapshotReader)reader).Version(((BoundedSnapshotReader)reader).AllowWideNativeSizes ? 2 : 1);
            if (version >= 1)
            {
                var length = ((BoundedSnapshotReader)reader).Count(192);
                stateString = string.Format("Loading {0} Native Objects", length);
                value = new PackedNativeUnityEngineObject[length];

                for (int n = 0, nend = value.Length; n < nend; ++n)
                {
                    value[n].isPersistent = reader.ReadBoolean();
                    value[n].isDontDestroyOnLoad = reader.ReadBoolean();
                    value[n].isManager = reader.ReadBoolean();
                    value[n].name = reader.ReadString();
                    value[n].instanceId = reader.ReadInt32();
                    value[n].size = version >= 2 ? reader.ReadInt64() : reader.ReadInt32();
                    value[n].nativeTypesArrayIndex = reader.ReadInt32();
                    value[n].hideFlags = (HideFlags)reader.ReadInt32();
                    value[n].nativeObjectAddress = reader.ReadInt64();

                    value[n].nativeObjectsArrayIndex = n;
                    value[n].managedObjectsArrayIndex = -1;
                }
            }
        }


    }
}
