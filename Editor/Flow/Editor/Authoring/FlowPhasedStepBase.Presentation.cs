using System;
using CodingRiver.UPilot.Highlighting;
using UnityEditor;
using UnityEngine;
using UnityEngine.UIElements;

namespace CodingRiver.UPilot.Flow
{
    public abstract partial class FlowPhasedStepBase
    {
        private HighlightHandle preview;
        private bool previewObservation;
        bool IFlowStepPresentation.WaitingForPresentation =>
            preview != null && !preview.IsFinished && !HasFailed && (!previewObservation || !IsRunning);
        void IFlowStepPresentation.ReleasePresentation() => preview?.Dispose();

        protected bool CanPreviewTarget => preview == null && AcceptedExecution && TargetHighlighter.IsEnabled &&
            !Application.isBatchMode && FlowStepServices.Current.CallbackExecutionDeadlineUtcMs -
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() > TargetHighlighter.HoldMilliseconds + 500L;

        protected string PreviewLabel =>
            ((FlowStepAttribute)Attribute.GetCustomAttribute(GetType(), typeof(FlowStepAttribute)))?.Subtitle ?? GetType().Name;

        protected void PreviewTargets(bool observation, params HighlightTarget[] targets)
        {
            if (!CanPreviewTarget) return;
            previewObservation = observation;
            preview = TargetHighlighter.Show(targets);
        }

        protected void PreviewElement(VisualElement element, bool observation = false)
        {
            if (element?.panel == null || !CanPreviewTarget) return;
            foreach (var window in Resources.FindObjectsOfTypeAll<EditorWindow>())
            {
                var root = window.rootVisualElement;
                if (root.panel == element.panel && (root == element || root.Contains(element)))
                {
                    PreviewTargets(observation, HighlightTarget.EditorElement(window, element, PreviewLabel));
                    return;
                }
            }
        }

        protected void PreviewWindowRect(EditorWindow window, Func<Rect?> geometry, bool observation)
        {
            if (CanPreviewTarget) PreviewTargets(observation, HighlightTarget.WindowRect(window, geometry, PreviewLabel));
        }
    }
}
