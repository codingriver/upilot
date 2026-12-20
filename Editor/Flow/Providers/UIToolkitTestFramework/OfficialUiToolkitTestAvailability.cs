using System;
using UnityEngine.UIElements.TestFramework;
using UnityEditor.UIElements.TestFramework;

namespace CodingRiver.UPilot.Flow
{
    public sealed class OfficialUiToolkitTestAvailability
    {
        public string EditorWindowFixtureTypeName { get; private set; }

        public string EditorWindowPanelSimulatorTypeName { get; private set; }

        public string PanelSimulatorTypeName { get; private set; }

        public bool HasEditorWindowFixture => !string.IsNullOrWhiteSpace(EditorWindowFixtureTypeName);

        public bool HasEditorWindowPanelSimulator => !string.IsNullOrWhiteSpace(EditorWindowPanelSimulatorTypeName);

        public bool HasPanelSimulator => !string.IsNullOrWhiteSpace(PanelSimulatorTypeName);

        public bool HasConfirmedUiDriver => HasEditorWindowPanelSimulator && HasPanelSimulator;

        public string Describe()
        {
            if (HasConfirmedUiDriver)
            {
                return $"{EditorWindowFixtureTypeName} + {EditorWindowPanelSimulatorTypeName} + {PanelSimulatorTypeName} (available via com.unity.ui.test-framework)";
            }

            if (HasEditorWindowFixture && HasEditorWindowPanelSimulator)
            {
                return $"{EditorWindowFixtureTypeName} + {EditorWindowPanelSimulatorTypeName} (missing PanelSimulator)";
            }

            if (HasEditorWindowFixture)
            {
                return $"{EditorWindowFixtureTypeName} (missing EditorWindowPanelSimulator / PanelSimulator)";
            }

            if (HasEditorWindowPanelSimulator)
            {
                return $"{EditorWindowPanelSimulatorTypeName} (missing EditorWindowUITestFixture / PanelSimulator)";
            }

            if (HasPanelSimulator)
            {
                return $"{PanelSimulatorTypeName} (missing EditorWindowUITestFixture / EditorWindowPanelSimulator)";
            }

            return "unavailable (EditorWindowUITestFixture, EditorWindowPanelSimulator, and PanelSimulator not found)";
        }

        public static OfficialUiToolkitTestAvailability Detect()
        {
            return new OfficialUiToolkitTestAvailability
            {
                EditorWindowFixtureTypeName = typeof(EditorWindowUITestFixture<>).FullName,
                EditorWindowPanelSimulatorTypeName = typeof(EditorWindowPanelSimulator).FullName,
                PanelSimulatorTypeName = typeof(PanelSimulator).FullName,
            };
        }
    }
}
