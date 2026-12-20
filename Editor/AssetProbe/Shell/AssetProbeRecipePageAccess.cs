using System;

namespace Codingriver.AssetProbe.Editor
{
    public interface IAssetProbeRecipePage : IDisposable
    {
        void Draw();
    }
    public static class AssetProbeRecipePageAccess
    {
        public static Func<Action, IAssetProbeRecipePage> Create;
    }
}
