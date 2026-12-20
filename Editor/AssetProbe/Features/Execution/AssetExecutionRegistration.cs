// SPDX-License-Identifier: MIT
using UnityEditor;

namespace Codingriver.AssetProbe.Editor
{
    [InitializeOnLoad]
    internal static class AssetExecutionRegistration
    {
        static AssetExecutionRegistration()
        {
            AssetProjectActions.Register(new AssetBuiltinValidationAction("subassets"));
            AssetProjectActions.Register(new AssetBuiltinValidationAction("sprite_replacement"));
            AssetOperationService.Register(new AssetCreateAdapter());
            AssetOperationService.Register(new AssetFileOperationAdapter("asset_copy"));
            AssetOperationService.Register(new AssetFileOperationAdapter("asset_move"));
            AssetOperationService.Register(new AssetFileOperationAdapter("asset_delete"));
            AssetOperationService.Register(new AssetPipelineOperationAdapter(false));
            AssetOperationService.Register(new AssetPipelineOperationAdapter(true));
            AssetOperationService.Register(new AssetProjectActionAdapter());
            AssetOperationService.Register(new AssetVerificationAdapter());
        }
    }
}
