using System;
using UnityEngine;
namespace CodingRiver.UPilot.Flow
{
    [Serializable] internal sealed class EditorModePhaseState
    {
        public bool requested, sceneOpened, returnRequested;
        public string scenePath = "", sceneGuid = "";
        public string unsavedScenePolicy = "block";
        public UPilotAutomationAuthorizationConfig scenePolicyAuthorization = new UPilotAutomationAuthorizationConfig();
        internal static EditorModePhaseState Read(string context) => JsonUtility.FromJson<EditorModePhaseState>(
            FlowStepContextJson.Checkpoint(context)) ?? new EditorModePhaseState();
    }
}
