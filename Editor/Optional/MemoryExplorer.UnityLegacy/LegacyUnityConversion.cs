// Heap Explorer for Unity. Copyright (c) 2019-2020 Peter Schraut (www.console-dev.de).
// MIT; see ../../MemoryExplorer/LICENSE.HeapExplorer.md. Adapted for UPilot.
#if UNITY_2022_3_OR_NEWER
using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEditor;
using UnityEditor.Profiling.Memory.Experimental;
using Kind = CodingRiver.UPilot.MemoryExplorer.PackedConnection.Kind;
namespace CodingRiver.UPilot.MemoryExplorer
{
    internal static class LegacyUnityConversion
    {
        public static PackedConnection[] ConvertPackedConnection(UnityEditor.Profiling.Memory.Experimental.PackedMemorySnapshot snapshot, ConversionAllocation allocation)
        {
            var result = new List<PackedConnection>(1024);
            var invalidIndices = 0;

            // Get all NativeObject instanceIds
            var nativeObjects = snapshot.nativeObjects;
            var nativeObjectsCount = nativeObjects.GetNumEntries();
            var nativeObjectsInstanceIds = new int[allocation.Count(nativeObjects.instanceId.GetNumEntries())];
            nativeObjects.instanceId.GetEntries(0, nativeObjects.instanceId.GetNumEntries(), ref nativeObjectsInstanceIds);

            // Create lookup table from instanceId to NativeObject arrayindex
            var instanceIdToNativeObjectIndex = new Dictionary<int, int>(nativeObjectsInstanceIds.Length);
            for (var n=0; n< nativeObjectsInstanceIds.Length; ++n)
                instanceIdToNativeObjectIndex.Add(nativeObjectsInstanceIds[n], n);

            // Connect NativeObject with its GCHandle
            var nativeObjectsGCHandleIndices = new int[allocation.Count(nativeObjects.gcHandleIndex.GetNumEntries())];
            nativeObjects.gcHandleIndex.GetEntries(0, nativeObjects.gcHandleIndex.GetNumEntries(), ref nativeObjectsGCHandleIndices);

            var gcHandles = snapshot.gcHandles;
            var gcHandlesCount = gcHandles.GetNumEntries();

            for (var n=0; n< nativeObjectsGCHandleIndices.Length; ++n)
            {
                allocation.Check();
                // Unity 2019.4.7f1 and earlier (maybe also newer) versions seem to have this issue:
                // (Case 1269293) PackedMemorySnapshot: nativeObjects.gcHandleIndex contains -1 always
                if (nativeObjectsGCHandleIndices[n] < 0 || nativeObjectsGCHandleIndices[n] >= gcHandlesCount)
                {
                    if (nativeObjectsGCHandleIndices[n] != -1)
                        invalidIndices++; // I guess -1 means no connection to a gcHandle

                    continue;
                }

                var packed = new PackedConnection();
                packed.from = n; // nativeObject index
                packed.fromKind = Kind.Native;
                packed.to = nativeObjectsGCHandleIndices[n]; // gcHandle index
                packed.toKind = Kind.GCHandle;

                result.Add(packed);
            }

            if (invalidIndices > 0)
                PackageDiagnostics.LogFormat("MemoryExplorer", LogType.Error, "Reconstructing native to gchandle connections. Found {0} invalid indices into nativeObjectsGCHandleIndices[{1}] array.", invalidIndices, gcHandlesCount);


            // Connect NativeObject with NativeObject

            var source = snapshot.connections;
            int[] sourceFrom = new int[allocation.Count(source.from.GetNumEntries())];
            source.from.GetEntries(0, source.from.GetNumEntries(), ref sourceFrom);

            int[] sourceTo = new int[allocation.Count(source.to.GetNumEntries())];
            source.to.GetEntries(0, source.to.GetNumEntries(), ref sourceTo);

            var invalidInstanceIDs = 0;
            invalidIndices = 0;

            for (int n = 0, nend = sourceFrom.Length; n < nend; ++n)
            {
                allocation.Check();
                var packed = new PackedConnection();

                if (!instanceIdToNativeObjectIndex.TryGetValue(sourceFrom[n], out packed.from))
                {
                    invalidInstanceIDs++;
                    continue; // NativeObject InstanceID not found
                }

                if (!instanceIdToNativeObjectIndex.TryGetValue(sourceTo[n], out packed.to))
                {
                    invalidInstanceIDs++;
                    continue; // NativeObject InstanceID not found
                }

                if (packed.from < 0 || packed.from >= nativeObjectsCount)
                {
                    invalidIndices++;
                    continue; // invalid index into array
                }

                if (packed.to < 0 || packed.to >= nativeObjectsCount)
                {
                    invalidIndices++;
                    continue; // invalid index into array
                }

                packed.fromKind = Kind.Native;
                packed.toKind = Kind.Native;

                result.Add(packed);
            }

            if (invalidIndices > 0)
                PackageDiagnostics.LogFormat("MemoryExplorer", LogType.Error, "Reconstructing native to native object connections. Found {0} invalid indices into nativeObjectsCount[{1}] array.", invalidIndices, nativeObjectsCount);

            if (invalidInstanceIDs > 0)
                PackageDiagnostics.LogFormat("MemoryExplorer", LogType.Error, "Reconstructing native to native object connections. Found {0} invalid instanceIDs.", invalidInstanceIDs, nativeObjectsCount);


            return result.ToArray();
        }
        public static PackedGCHandle[] ConvertPackedGCHandle(UnityEditor.Profiling.Memory.Experimental.PackedMemorySnapshot snapshot, ConversionAllocation allocation)
        {
            var source = snapshot.gcHandles;
            var value = new PackedGCHandle[allocation.Count(source.GetNumEntries())];

            var sourceTargets = new ulong[allocation.Count(source.target.GetNumEntries())];
            source.target.GetEntries(0, source.target.GetNumEntries(), ref sourceTargets);

            for (int n = 0, nend = value.Length; n < nend; ++n)
            {
                allocation.Check();
                value[n] = new PackedGCHandle
                {
                    target = sourceTargets[n],
                    gcHandlesArrayIndex = n,
                    managedObjectsArrayIndex = -1,
                };
            }
            return value;
        }
        public static PackedManagedType[] ConvertPackedManagedType(UnityEditor.Profiling.Memory.Experimental.PackedMemorySnapshot snapshot, ConversionAllocation allocation)
        {
            var source = snapshot.typeDescriptions;
            var value = new PackedManagedType[allocation.Count(source.GetNumEntries())];

            var sourceAssembly = new string[allocation.Count(source.assembly.GetNumEntries())];
            source.assembly.GetEntries(0, source.assembly.GetNumEntries(), ref sourceAssembly);

            var sourceFlags = new TypeFlags[allocation.Count(source.flags.GetNumEntries())];
            source.flags.GetEntries(0, source.flags.GetNumEntries(), ref sourceFlags);

            var sourceName = new string[allocation.Count(source.typeDescriptionName.GetNumEntries())];
            source.typeDescriptionName.GetEntries(0, source.typeDescriptionName.GetNumEntries(), ref sourceName);

            var sourceSize = new int[allocation.Count(source.size.GetNumEntries())];
            source.size.GetEntries(0, source.size.GetNumEntries(), ref sourceSize);

            var sourceTypeInfoAddress = new ulong[allocation.Count(source.typeInfoAddress.GetNumEntries())];
            source.typeInfoAddress.GetEntries(0, source.typeInfoAddress.GetNumEntries(), ref sourceTypeInfoAddress);

            var sourceTypeIndex = new int[allocation.Count(source.typeIndex.GetNumEntries())];
            source.typeIndex.GetEntries(0, source.typeIndex.GetNumEntries(), ref sourceTypeIndex);

            var sourceBaseOrElementTypeIndex = new int[allocation.Count(source.baseOrElementTypeIndex.GetNumEntries())];
            source.baseOrElementTypeIndex.GetEntries(0, source.baseOrElementTypeIndex.GetNumEntries(), ref sourceBaseOrElementTypeIndex);

            var sourceStaticFieldBytes = new byte[allocation.Count(source.staticFieldBytes.GetNumEntries())][];
            source.staticFieldBytes.GetEntries(0, source.staticFieldBytes.GetNumEntries(), ref sourceStaticFieldBytes);

            var sourceFieldIndices = new int[allocation.Count(source.fieldIndices.GetNumEntries())][];
            source.fieldIndices.GetEntries(0, source.fieldIndices.GetNumEntries(), ref sourceFieldIndices);

            // fields
            var desc = snapshot.fieldDescriptions;

            var fieldName = new string[allocation.Count(desc.fieldDescriptionName.GetNumEntries())];
            desc.fieldDescriptionName.GetEntries(0, desc.fieldDescriptionName.GetNumEntries(), ref fieldName);

            var fieldStatic = new bool[allocation.Count(desc.isStatic.GetNumEntries())];
            desc.isStatic.GetEntries(0, desc.isStatic.GetNumEntries(), ref fieldStatic);

            var fieldOffset = new int[allocation.Count(desc.offset.GetNumEntries())];
            desc.offset.GetEntries(0, desc.offset.GetNumEntries(), ref fieldOffset);

            var fieldTypeIndex = new int[allocation.Count(desc.typeIndex.GetNumEntries())];
            desc.typeIndex.GetEntries(0, desc.typeIndex.GetNumEntries(), ref fieldTypeIndex);

            var sourceFieldDescriptions = new PackedManagedField[allocation.Count(desc.GetNumEntries())];
            for (int n=0, nend = sourceFieldDescriptions.Length; n < nend; ++n)
            {
                allocation.Check();
                sourceFieldDescriptions[n].name = fieldName[n];
                sourceFieldDescriptions[n].isStatic = fieldStatic[n];
                sourceFieldDescriptions[n].offset = fieldOffset[n];
                sourceFieldDescriptions[n].managedTypesArrayIndex = fieldTypeIndex[n];
            }

            for (int n = 0, nend = value.Length; n < nend; ++n)
            {
                allocation.Check();
                value[n] = new PackedManagedType
                {
                    isValueType = (sourceFlags[n] & TypeFlags.kValueType) != 0,
                    isArray = (sourceFlags[n] & TypeFlags.kArray) != 0,
                    arrayRank = (int)(sourceFlags[n] & TypeFlags.kArrayRankMask)>>16,
                    name = sourceName[n],
                    assembly = sourceAssembly[n],
                    staticFieldBytes = sourceStaticFieldBytes[n],
                    baseOrElementTypeIndex = sourceBaseOrElementTypeIndex[n],
                    size = sourceSize[n],
                    typeInfoAddress = sourceTypeInfoAddress[n],
                    managedTypesArrayIndex = sourceTypeIndex[n],

                    nativeTypeArrayIndex = -1,
                };

                value[n].fields = new PackedManagedField[allocation.Count((uint)sourceFieldIndices[n].Length)];
                for (var j=0; j< sourceFieldIndices[n].Length; ++j)
                {
                allocation.Check();
                    var i = sourceFieldIndices[n][j];
                    value[n].fields[j].name = sourceFieldDescriptions[i].name;
                    value[n].fields[j].offset = sourceFieldDescriptions[i].offset;
                    value[n].fields[j].isStatic = sourceFieldDescriptions[i].isStatic;
                    value[n].fields[j].managedTypesArrayIndex = sourceFieldDescriptions[i].managedTypesArrayIndex;
                }

                // namespace-less types have a preceding dot, which we remove here
                if (value[n].name != null && value[n].name.Length > 0 && value[n].name[0] == '.')
                    value[n].name = value[n].name.Substring(1);

            }
            return value;
        }
        public static PackedMemorySection[] ConvertPackedMemorySection(UnityEditor.Profiling.Memory.Experimental.PackedMemorySnapshot snapshot, ConversionAllocation allocation)
        {
            var source = snapshot.managedHeapSections;
            var value = new PackedMemorySection[allocation.Count(source.GetNumEntries())];

            var sourceBytes = new byte[allocation.Count(source.bytes.GetNumEntries())][];
            source.bytes.GetEntries(0, source.bytes.GetNumEntries(), ref sourceBytes);

            var sourceStartAddresses = new ulong[allocation.Count(source.startAddress.GetNumEntries())];
            source.startAddress.GetEntries(0, source.startAddress.GetNumEntries(), ref sourceStartAddresses);

            for (int n = 0, nend = value.Length; n < nend; ++n)
            {
                allocation.Check();
                value[n] = new PackedMemorySection
                {
                    bytes = sourceBytes[n],
                    startAddress = sourceStartAddresses[n],
                    arrayIndex = -1
                };
            }
            return value;
        }
        public static PackedNativeType[] ConvertPackedNativeType(UnityEditor.Profiling.Memory.Experimental.PackedMemorySnapshot snapshot, ConversionAllocation allocation)
        {
            var source = snapshot.nativeTypes;
            var value = new PackedNativeType[allocation.Count(source.GetNumEntries())];

            var sourceTypeName = new string[allocation.Count(source.typeName.GetNumEntries())];
            source.typeName.GetEntries(0, source.typeName.GetNumEntries(), ref sourceTypeName);

            var sourceNativeBaseTypeArrayIndex = new int[allocation.Count(source.nativeBaseTypeArrayIndex.GetNumEntries())];
            source.nativeBaseTypeArrayIndex.GetEntries(0, source.nativeBaseTypeArrayIndex.GetNumEntries(), ref sourceNativeBaseTypeArrayIndex);

            for (int n = 0, nend = value.Length; n < nend; ++n)
            {
                allocation.Check();
                value[n] = new PackedNativeType
                {
                    name = sourceTypeName[n],
                    nativeBaseTypeArrayIndex = sourceNativeBaseTypeArrayIndex[n],
                    nativeTypeArrayIndex = n,
                    managedTypeArrayIndex = -1,
                };
            };

            return value;
        }
        public static PackedNativeUnityEngineObject[] ConvertPackedNativeUnityEngineObject(UnityEditor.Profiling.Memory.Experimental.PackedMemorySnapshot snapshot, ConversionAllocation allocation)
        {
            var source = snapshot.nativeObjects;
            var value = new PackedNativeUnityEngineObject[allocation.Count(source.GetNumEntries())];

            var sourceFlags = new ObjectFlags[allocation.Count(source.flags.GetNumEntries())];
            source.flags.GetEntries(0, source.flags.GetNumEntries(), ref sourceFlags);

            var sourceObjectNames = new string[allocation.Count(source.objectName.GetNumEntries())];
            source.objectName.GetEntries(0, source.objectName.GetNumEntries(), ref sourceObjectNames);

            var sourceInstanceIds = new int[allocation.Count(source.instanceId.GetNumEntries())];
            source.instanceId.GetEntries(0, source.instanceId.GetNumEntries(), ref sourceInstanceIds);

            var sourceSizes = new ulong[allocation.Count(source.size.GetNumEntries())];
            source.size.GetEntries(0, source.size.GetNumEntries(), ref sourceSizes);

            var sourceNativeTypeArrayIndex = new int[allocation.Count(source.nativeTypeArrayIndex.GetNumEntries())];
            source.nativeTypeArrayIndex.GetEntries(0, source.nativeTypeArrayIndex.GetNumEntries(), ref sourceNativeTypeArrayIndex);

            var sourceHideFlags = new HideFlags[allocation.Count(source.hideFlags.GetNumEntries())];
            source.hideFlags.GetEntries(0, source.hideFlags.GetNumEntries(), ref sourceHideFlags);

            var sourceNativeObjectAddress = new ulong[allocation.Count(source.nativeObjectAddress.GetNumEntries())];
            source.nativeObjectAddress.GetEntries(0, source.nativeObjectAddress.GetNumEntries(), ref sourceNativeObjectAddress);

            for (int n = 0, nend = value.Length; n < nend; ++n)
            {
                allocation.Check();
                value[n] = new PackedNativeUnityEngineObject
                {
                    isPersistent = (sourceFlags[n] & ObjectFlags.IsPersistent) != 0,
                    isDontDestroyOnLoad = (sourceFlags[n] & ObjectFlags.IsDontDestroyOnLoad) != 0,
                    isManager = (sourceFlags[n] & ObjectFlags.IsManager) != 0,
                    name = sourceObjectNames[n],
                    instanceId = sourceInstanceIds[n],
                    size = checked((long)sourceSizes[n]), // TODO: should be ulong
                    nativeTypesArrayIndex = sourceNativeTypeArrayIndex[n],
                    hideFlags = sourceHideFlags[n],
                    nativeObjectAddress = (long)sourceNativeObjectAddress[n], // TODO: should be ulong

                    nativeObjectsArrayIndex = n,
                    managedObjectsArrayIndex = -1,
                };
            }

            return value;
        }
        public static PackedVirtualMachineInformation ConvertPackedVirtualMachineInformation(UnityEditor.Profiling.Memory.Experimental.PackedMemorySnapshot snapshot, ConversionAllocation allocation)
        {
            var source = snapshot.virtualMachineInformation;

            var value = new PackedVirtualMachineInformation
            {
                pointerSize = source.pointerSize,
                objectHeaderSize = source.objectHeaderSize,
                arrayHeaderSize = source.arrayHeaderSize,
                arrayBoundsOffsetInHeader = source.arrayBoundsOffsetInHeader,
                arraySizeOffsetInHeader = source.arraySizeOffsetInHeader,
                allocationGranularity = source.allocationGranularity,
                heapFormatVersion = 2019,
            };
            return value;
        }
    }
}
#endif
