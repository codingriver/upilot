// SPDX-License-Identifier: MIT
using System;
using System.IO;
using System.Threading;

namespace CodingRiver.UPilot.MemoryExplorer
{
    public partial class PackedMemorySnapshot
    {
        private long _derivedBytes;
        private long _baseBytes = -1;
        public void ReserveDerived(long bytes)
        {
            CheckWork();
            if (_baseBytes < 0)
            {
                long total = 1024 * 1024;
                total = checked(total + nativeObjects.LongLength * 192 + nativeTypes.LongLength * 128 + connections.LongLength * 32 + gcHandles.LongLength * 32 + managedTypes.LongLength * 256);
                foreach (var item in nativeObjects) total = checked(total + (item.name?.Length ?? 0) * 2L);
                bool lazyHeap = false;
                foreach (var section in managedHeapSections) { if (section.source != null) lazyHeap = true; else total = checked(total + (long)section.size); }
                if (lazyHeap) total = checked(total + Math.Min(128L * 1024 * 1024, AllocationLimit / 3) * 2);
                foreach (var type in managedTypes) total = checked(total + (type.staticFieldBytes?.LongLength ?? 0) + (type.fields?.LongLength ?? 0) * 128 + ((type.name?.Length ?? 0) + (type.assembly?.Length ?? 0)) * 2L);
                _baseBytes = total;
            }
            if (bytes < 0 || bytes > AllocationLimit - _baseBytes - _derivedBytes) throw new InvalidDataException("SNAPSHOT_DERIVED_ALLOCATION_LIMIT");
            _derivedBytes += bytes;
        }
        public void RequireFullHeapBudget()
        {
            ReserveDerived(0); long total = checked(_baseBytes + _derivedBytes);
            foreach (var section in managedHeapSections) if (section.source != null) total = checked(total + (long)section.size);
            if (total > AllocationLimit) throw new InvalidDataException("FULL_GUI_RESIDENT_BUDGET_EXCEEDED");
        }
        public void CheckWork()
        {
            if (abortActiveStepRequested) throw new OperationCanceledException("Snapshot analysis cancelled.");
            WorkBudget?.Check();
        }

        internal void ValidateTables()
        {
            if (!BitConverter.IsLittleEndian) throw new NotSupportedException("Legacy snapshots require little-endian decoding.");
            var vm = virtualMachineInformation;
            if (vm.pointerSize != 4 && vm.pointerSize != 8) throw new InvalidDataException("Unsupported VM pointer size.");
            if (vm.objectHeaderSize < vm.pointerSize || vm.objectHeaderSize > 256 || vm.arrayHeaderSize < vm.objectHeaderSize || vm.arrayHeaderSize > 512)
                throw new InvalidDataException("Invalid VM header layout.");
            if (NativeSizesWereLegacy32Bit) CoverageWarnings.Add("Legacy native sizes were stored as Int32; prior producer overflow cannot be recovered.");
            CoverageWarnings.Add("Legacy managed crawler omits some nested value-type references; root-path absence does not prove absence of references.");
            foreach (var obj in nativeObjects)
            {
                CheckWork();
                if (obj.nativeTypesArrayIndex < 0 || obj.nativeTypesArrayIndex >= nativeTypes.Length) throw new InvalidDataException("Native type index out of range.");
                if (obj.size < 0) throw new InvalidDataException("Legacy native size is negative/overflowed; cannot establish valid totals.");
            }
            for (int i = 0; i < managedTypes.Length; i++)
            {
                var type = managedTypes[i]; CheckWork();
                if (type.size < 0 || type.arrayRank < 0 || type.arrayRank > 32 || type.managedTypesArrayIndex != i)
                    throw new InvalidDataException("Invalid managed type layout/index.");
                if (type.baseOrElementTypeIndex < -1 || type.baseOrElementTypeIndex >= managedTypes.Length) throw new InvalidDataException("Managed base/element index out of range.");
                foreach (var field in type.fields ?? Array.Empty<PackedManagedField>())
                    if (field.offset < 0 || field.managedTypesArrayIndex < 0 || field.managedTypesArrayIndex >= managedTypes.Length)
                        throw new InvalidDataException("Managed field layout out of range.");
            }
            foreach (var section in managedHeapSections)
                if (section.size > ulong.MaxValue - section.startAddress) throw new InvalidDataException("Heap address overflow.");
        }
        public void ValidateImportedTables() => ValidateTables();
    }
}
