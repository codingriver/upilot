using System;
using System.Linq;
using CodingRiver.UPilot.Flow;
using UnityEngine;

namespace CodingRiver.UPilot.Acceptance
{
    public static class UiFixtureSession
    {
        private static UPilotRuntimeUiFixtureOwner owner;
        private static RuntimeUiRelease release;
        private static string run;
        private static bool background;

        public static string ActiveRun()
        {
            var services = FlowStepServices.Current;
            if (!services.IsAcceptedCallback || string.IsNullOrEmpty(services.CallbackOperationId))
                throw new InvalidOperationException("A committed Flow callback is required.");
            var status = JsonUtility.FromJson<FlowStatusSnapshot>(FlowExecutionService.StatusFlowJson());
            if (!status.@case.active || string.IsNullOrEmpty(status.@case.runId))
                throw new InvalidOperationException("Expected an active Flow Case.");
            return status.@case.runId;
        }

        public static void Open(string backend)
        {
            if (!Application.isPlaying || run != null || Resources.FindObjectsOfTypeAll<GameObject>().Any(go =>
                go.scene.IsValid() && (go.name == UPilotRuntimeUiFixtureOwner.RootName || go.name == RuntimeUiRelease.Marker)))
                throw new InvalidOperationException("Runtime UI requires PlayMode and an unoccupied test scene.");
            if (!UPilotRuntimeUiFixtureOwner.Factories.TryGetValue(backend, out var create))
                throw new InvalidOperationException("Missing fixture adapter " + backend);
            run = ActiveRun();
            background = Application.runInBackground;
            Application.runInBackground = true;
            if (!Application.runInBackground) throw new InvalidOperationException("Background execution unavailable.");
            owner = create(run);
            if (!owner || owner.OwnerRunId != run) throw new InvalidOperationException("Runtime fixture ownership lost.");
        }

        public static void Release()
        {
            if (run == null) return;
            if (run != ActiveRun() || release || !Application.runInBackground)
                throw new InvalidOperationException("Runtime fixture environment changed.");
            if (!owner)
            {
                // A factory can fail after creating the root, before returning it.
                owner = Resources.FindObjectsOfTypeAll<UPilotRuntimeUiFixtureOwner>().SingleOrDefault(o => o.OwnerRunId == run);
                if (!owner) return;
            }
            if (owner.OwnerRunId != run) throw new InvalidOperationException("Runtime owner changed.");
            release = new GameObject(RuntimeUiRelease.Marker).AddComponent<RuntimeUiRelease>();
            release.Release(owner);
        }

        public static void PrepareScenario(string scenario)
        {
            if (!Application.isPlaying || !owner || owner.OwnerRunId != run || run != ActiveRun()
                || release || owner.PrepareScenario == null)
                throw new InvalidOperationException("An owned runtime UI fixture with a selected tab is required.");
            owner.PrepareScenario(scenario);
        }

        public static bool VerifyRelease()
        {
            if (run == null) return true;
            if (run != ActiveRun() || owner || release || (!ReferenceEquals(release, null) && !release.Verified)
                || !Application.runInBackground || Resources.FindObjectsOfTypeAll<UPilotRuntimeUiFixtureOwner>().Any(o => o.OwnerRunId == run))
                throw new InvalidOperationException("Runtime UI resource release not confirmed.");
            Application.runInBackground = background;
            if (Application.runInBackground != background) throw new InvalidOperationException("Background setting not restored.");
            run = null;
            release = null;
            owner = null;
            return true;
        }
    }
}
