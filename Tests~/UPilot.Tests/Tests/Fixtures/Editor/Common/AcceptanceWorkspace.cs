using System;
using UnityEditor;
namespace CodingRiver.UPilot.Acceptance
{
    public static class AcceptanceWorkspace
    {
        public const string Root = "Assets/UPilotTestWorkspace";
        public static void Ensure()
        {
            if (AssetDatabase.IsValidFolder(Root)) return;
            if (string.IsNullOrEmpty(AssetDatabase.CreateFolder("Assets", "UPilotTestWorkspace")))
                throw new InvalidOperationException("ACCEPTANCE_WORKSPACE_CREATION_FAILED");
        }
    }
}
