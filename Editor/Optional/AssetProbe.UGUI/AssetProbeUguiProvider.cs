using UnityEditor;
using UnityEngine;
using UnityEngine.UI;
using Codingriver.AssetProbe.Editor;

namespace CodingRiver.UPilot.AssetProbeIntegration
{
    [InitializeOnLoad]
    internal sealed class AssetProbeUguiProvider : IAuditUiProvider
    {
        static AssetProbeUguiProvider() { AuditUiAccess.Provider = new AssetProbeUguiProvider(); }
        public bool IsImage(Component component) => component is Image;
        public bool IsText(Component component) => component is Text;
        public bool TryReadText(Component component, out string text)
        {
            text = (component as Text)?.text;
            return component is Text;
        }
    }
}
