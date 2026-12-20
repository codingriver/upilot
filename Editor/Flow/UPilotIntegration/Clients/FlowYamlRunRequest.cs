using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public sealed class FlowYamlRunRequest
    {
        public IReadOnlyList<string> YamlPaths = Array.Empty<string>();
        public FlowRunOptions Options = new FlowRunOptions();
        public CancellationToken CancellationToken;
        public VisualElement RootOverride;
        public Func<string, string, bool> Filter;
        public Action<int, int, string> CaseStarted;
        public Action<int, int, string, FlowCaseRunResult> CaseCompleted;
        public Action<string, FlowFixtureContext> ContextReady;
        public int CaseIndexOffset;
        public int TotalCases;
    }
}
