using CodingRiver.UPilot.UGUILayout;
using UnityEditor;

namespace CodingRiver.UPilot
{
    [InitializeOnLoad]
    internal static class UPilotTraceLayoutAdapter
    {
        static UPilotTraceLayoutAdapter()
        {
            UGUILayoutNavigation.OpenPropertyTrace = UPilotMonoHookWindow.OpenUiProperties;
        }
    }
}
