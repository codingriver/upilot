// SPDX-License-Identifier: MIT
using System;
using System.IO;

namespace CodingRiver.UPilot.MemoryExplorer
{
    internal sealed class ConversionAllocation
    {
        private readonly MemoryWorkBudget _budget;
        private readonly long _limit;
        private long _reserved;
        internal ConversionAllocation(MemoryWorkBudget budget, long limit, long fileLength)
        { _budget = budget; _limit = limit; _reserved = checked(fileLength * 3); if (_reserved > limit) throw new InvalidDataException("RAW_ADAPTER_PEAK_LIMIT"); }
        internal int Count(uint count)
        {
            Check(); long required = checked(count * 192L);
            if (count > 4000000 || required > _limit - _reserved) throw new InvalidDataException("RAW_TABLE_ALLOCATION_LIMIT");
            _reserved += required; return checked((int)count);
        }
        internal void Check() => _budget.Check();
    }
}
