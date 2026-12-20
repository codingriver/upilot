using CodingRiver.UPilot.Flow.Editor;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow.Integration
{
    public sealed partial class FlowRegistryIntegration : IFlowFixtureNativeResourceServices<VisualElement>
    {
        public IFlowFixtureNativeResources<VisualElement> CreateFixtureNativeResources(string editorIdentity) =>
            new FlowFixtureNativeResources(editorIdentity);
    }
}
