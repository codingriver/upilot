using System;
using System.Collections.Generic;
using System.Linq;

namespace CodingRiver.UPilot.Flow.Core
{
    internal static class FlowFixtureOperations
    {
        internal static bool Allowed(FlowNativeResourceKind kind, FlowNativeResourceOperation operation, string purpose)
        {
            if (purpose == "acquire" || purpose == "Acquire")
            {
                if (kind == FlowNativeResourceKind.Host)
                    return operation == FlowNativeResourceOperation.CloseFrozen || operation == FlowNativeResourceOperation.Create
                        || operation == FlowNativeResourceOperation.Show || operation == FlowNativeResourceOperation.Focus
                        || operation == FlowNativeResourceOperation.Prepare || operation == FlowNativeResourceOperation.Observe
                        || operation == FlowNativeResourceOperation.Verify;
                if (kind == FlowNativeResourceKind.UiSession)
                    return operation == FlowNativeResourceOperation.Create || operation == FlowNativeResourceOperation.Prepare
                        || operation == FlowNativeResourceOperation.InputSetUp || operation == FlowNativeResourceOperation.CreateDevices
                        || operation == FlowNativeResourceOperation.EventSetUp || operation == FlowNativeResourceOperation.FrameUpdate
                        || operation == FlowNativeResourceOperation.MenuFixtureCreate || operation == FlowNativeResourceOperation.MenuInitialize
                        || operation == FlowNativeResourceOperation.MenuSetUp
                        || operation == FlowNativeResourceOperation.Bind || operation == FlowNativeResourceOperation.Observe
                        || operation == FlowNativeResourceOperation.Verify;
            }
            if (purpose == "release" || purpose == "Release")
            {
                if (kind == FlowNativeResourceKind.Host)
                    return operation == FlowNativeResourceOperation.Detach || operation == FlowNativeResourceOperation.CloseOwned
                        || operation == FlowNativeResourceOperation.Observe || operation == FlowNativeResourceOperation.Verify;
                if (kind == FlowNativeResourceKind.UiSession)
                    return operation == FlowNativeResourceOperation.Detach || operation == FlowNativeResourceOperation.Dispose
                        || operation == FlowNativeResourceOperation.EventTearDown || operation == FlowNativeResourceOperation.DestroyDevices
                        || operation == FlowNativeResourceOperation.InputTearDown || operation == FlowNativeResourceOperation.MenuTearDown
                        || operation == FlowNativeResourceOperation.MenuShutdown || operation == FlowNativeResourceOperation.MenuFixtureDispose
                        || operation == FlowNativeResourceOperation.Observe
                        || operation == FlowNativeResourceOperation.Verify;
            }
            return false;
        }

        internal static bool ValidPolicy(IReadOnlyList<FlowFixtureOperationTemplate> acquire,
            IReadOnlyList<FlowFixtureOperationTemplate> release, string acquisition, string close)
        {
            int hostCreate = acquire.Count(p => p.Resource == FlowNativeResourceKind.Host && p.Operation == FlowNativeResourceOperation.Create);
            if (hostCreate != (acquisition == "BorrowExact" ? 0 : 1)) return false;
            if (acquisition != "ReopenFrozenMatches" && acquire.Any(p => p.Operation == FlowNativeResourceOperation.CloseFrozen)) return false;
            int createAt = acquire.ToList().FindIndex(p => p.Resource == FlowNativeResourceKind.Host && p.Operation == FlowNativeResourceOperation.Create);
            if (acquire.Where((p, i) => i > createAt && createAt >= 0).Any(p => p.Operation == FlowNativeResourceOperation.CloseFrozen)) return false;
            if (acquire.Where((p, i) => i < createAt).Any(p => p.Resource == FlowNativeResourceKind.Host && p.Operation != FlowNativeResourceOperation.CloseFrozen && p.Operation != FlowNativeResourceOperation.Prepare)) return false;
            if (acquire.Count(p => p.Resource == FlowNativeResourceKind.UiSession && p.Operation == FlowNativeResourceOperation.Create) != 1) return false;
            int sessionAt = acquire.ToList().FindIndex(p => p.Resource == FlowNativeResourceKind.UiSession && p.Operation == FlowNativeResourceOperation.Create);
            if (sessionAt < createAt || acquire.Where((p, i) => i < sessionAt).Any(p => p.Resource == FlowNativeResourceKind.UiSession)) return false;
            if (acquire.Count(p => p.Resource == FlowNativeResourceKind.UiSession && p.Operation == FlowNativeResourceOperation.Bind) != 1) return false;
            int closes = release.Count(p => p.Resource == FlowNativeResourceKind.Host && p.Operation == FlowNativeResourceOperation.CloseOwned);
            if (closes != (close == "CloseOwned" ? 1 : 0)) return false;
            if (release.Any(p => p.Resource == FlowNativeResourceKind.Host && p.Operation == FlowNativeResourceOperation.Detach) && close != "Detach") return false;
            // Once Host teardown starts, session teardown may not follow it.
            bool hostRelease = false;
            foreach (var operation in release)
            { if (operation.Resource == FlowNativeResourceKind.Host) hostRelease = true; else if (hostRelease) return false; }
            int hostDetach = release.Count(p => p.Resource == FlowNativeResourceKind.Host && p.Operation == FlowNativeResourceOperation.Detach);
            if (hostDetach != (close == "Detach" ? 1 : 0)) return false;
            int detachAt = release.ToList().FindIndex(p => p.Resource == FlowNativeResourceKind.UiSession && p.Operation == FlowNativeResourceOperation.Detach);
            int disposeAt = release.ToList().FindIndex(p => p.Resource == FlowNativeResourceKind.UiSession && p.Operation == FlowNativeResourceOperation.Dispose);
            return release.Count(p => p.Resource == FlowNativeResourceKind.UiSession && p.Operation == FlowNativeResourceOperation.Detach) == 1
                && release.Count(p => p.Resource == FlowNativeResourceKind.UiSession && p.Operation == FlowNativeResourceOperation.Dispose) == 1
                && detachAt < disposeAt
                && !release.Where((p, i) => i > disposeAt).Any(p => p.Resource == FlowNativeResourceKind.UiSession
                    && p.Operation != FlowNativeResourceOperation.Observe && p.Operation != FlowNativeResourceOperation.Verify);
        }
    }
}
