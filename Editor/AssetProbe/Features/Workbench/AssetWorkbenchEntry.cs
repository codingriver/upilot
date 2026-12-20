// SPDX-License-Identifier: MIT
using System;
using System.Globalization;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable]
    internal sealed class AssetWorkbenchEntry
    {
        public string guid;
        public long localFileId;
        public string name;
        public string path;
        public string group;

        public string Id => (guid ?? string.Empty).ToLowerInvariant() + ":" + localFileId.ToString(CultureInfo.InvariantCulture);

        internal AssetWorkbenchEntry Copy() => new AssetWorkbenchEntry
        {
            guid = (guid ?? string.Empty).ToLowerInvariant(), localFileId = localFileId,
            name = name ?? string.Empty, path = path ?? string.Empty, group = group ?? string.Empty
        };
    }
}
