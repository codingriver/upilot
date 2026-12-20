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
    // A dump of a piece of memory from the player that's being profiled.
    [Serializable]
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
    public struct PackedMemorySection
    {
        // The actual bytes of the memory dump.
        private System.Byte[] _resident;
        [NonSerialized] public MemorySectionSource source;
        public System.Byte[] bytes { get => _resident ?? source?.Read(); set { _resident = value; source = null; } }
        public void Pin() { if (_resident == null && source != null) _resident = source.Read(); }

        // The start address of this piece of memory.
        public System.UInt64 startAddress;

        // The index into the snapshot.managedHeapSections array
        [System.NonSerialized]
        public int arrayIndex;

        public ulong size
        {
            get
            {
                if (_resident != null) return (ulong)_resident.LongLength;
                if (source != null) return (ulong)source.Length;
                return 0;
            }
        }

        const System.Int32 k_Version = 1;

        public static void Write(System.IO.BinaryWriter writer, PackedMemorySection[] value)
        {
            writer.Write(k_Version);
            writer.Write(value.Length);

            for (int n = 0, nend = value.Length; n < nend; ++n)
            {
                writer.Write((System.Int32)value[n].bytes.Length);
                writer.Write(value[n].bytes);
                writer.Write(value[n].startAddress);
            }
        }

        public static void Read(System.IO.BinaryReader reader, out PackedMemorySection[] value, out string stateString)
        {
            value = new PackedMemorySection[0];
            stateString = "";

            var version = ((BoundedSnapshotReader)reader).Version(1);
            if (version >= 1)
            {
                var length = ((BoundedSnapshotReader)reader).Count(192);
                value = new PackedMemorySection[length];

                var onePercent = Math.Max(1, value.Length / 100);
                for (int n = 0, nend = value.Length; n < nend; ++n)
                {
                    if ((n % onePercent) == 0)
                        stateString = string.Format("Loading Managed Heap Sections\n{0}/{1}, {2:F0}% done", n + 1, length, ((n + 1) / (float)length) * 100);

                    var count = reader.ReadInt32();
                    value[n].bytes = reader.ReadBytes(count);
                    value[n].startAddress = reader.ReadUInt64();
                    value[n].arrayIndex = -1;
                }
            }
        }


    }

}
