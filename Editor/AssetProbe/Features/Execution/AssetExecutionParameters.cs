// SPDX-License-Identifier: MIT
using System;

namespace Codingriver.AssetProbe.Editor
{
    [Serializable] public sealed class AssetPathMapping { public string sourceGuid, targetPath; }
    [Serializable] public sealed class AssetCopyParameters { public AssetPathMapping[] mappings; }
    [Serializable] public sealed class AssetMoveParameters { public AssetPathMapping[] mappings; }
    [Serializable] public sealed class AssetDeleteParameters { public string[] assetGuids; }
    [Serializable] public sealed class AssetReimportParameters { public string[] assetGuids; }
    [Serializable] public sealed class AssetAtlasPackParameters { public string[] atlasGuids; public string buildTarget; }
    [Serializable] public sealed class AssetCreateParameters
    {
        public string templateId, templateVersion, assetPath;
        public string parametersJson = "{}";
    }
    [Serializable] public sealed class AssetProjectActionParameters
    {
        public string actionId, actionVersion;
        public string parametersJson = "{}";
    }
}
