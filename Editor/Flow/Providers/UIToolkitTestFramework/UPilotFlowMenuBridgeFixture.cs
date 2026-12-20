using System;
using UnityEngine.UIElements.TestFramework;

namespace CodingRiver.UPilot.Flow
{
    public sealed class UPilotFlowMenuBridgeFixture : UITestFixture
    {
        public UPilotFlowMenuBridgeFixture(PanelSimulator simulator)
            : base(FixtureType.Editor)
        {
            if (simulator == null)
            {
                throw new ArgumentNullException(nameof(simulator));
            }

            clearContentAfterTest = false;
            simulate = simulator;
        }
    }
}
