// SPDX-License-Identifier: MIT
using System;
using UnityEngine;

namespace CodingRiver.UPilot.Rendering
{
    public static class RenderingSamplePlan
    {
        [Serializable] private sealed class Arguments
        { public string mode, geometry; public int instanceCount, warmupFrames, sampleFrames, rounds, timeoutSeconds; public string[] markerNames; }
        /// <summary>Pure authoring; never switches mode or starts work.</summary>
        public static string Build(RenderingSampleRequest request)
        {
            if (request == null || request.instanceCount < 1 || request.instanceCount > 5000 || request.rounds < 1 || request.rounds > 10 || request.warmupFrames < 1 || request.warmupFrames > 3600 || request.sampleFrames < 1 || request.sampleFrames > 3600 || request.timeoutSeconds < 30 || request.timeoutSeconds > 600) throw new ArgumentException("Sample plan bounds exceeded.");
            if (request.mode != "baseline" && request.mode != "static" && request.mode != "instancing" || request.geometry != "triangle" && request.geometry != "quad") throw new ArgumentException("Unsupported sample variant/geometry.");
            if (request.markerNames != null && (request.markerNames.Length > 64 || Array.Exists(request.markerNames, value => string.IsNullOrWhiteSpace(value) || value.Length > 256))) throw new ArgumentException("Invalid explicit marker names.");
            string arguments = JsonUtility.ToJson(new Arguments { mode = request.mode, geometry = request.geometry, instanceCount = request.instanceCount, warmupFrames = request.warmupFrames, sampleFrames = request.sampleFrames, rounds = request.rounds, timeoutSeconds = request.timeoutSeconds, markerNames = request.markerNames ?? Array.Empty<string>() });
            long timeout = request.timeoutSeconds * 1000L + 5000, total = timeout + 280000;
            return "{\"format\":\"upilot.flow\",\"schemaVersion\":2,\"name\":\"Rendering sample\",\"budget\":{\"totalMs\":" + total + "},\"caseDefinitions\":[{\"caseId\":\"sample\",\"normal\":{\"kind\":\"Sequence\",\"nodeId\":\"normal\",\"children\":[{\"kind\":\"Action\",\"nodeId\":\"enter\",\"stepId\":\"upilot.enter_play_mode\",\"arguments\":{},\"timeoutMs\":120000,\"cleanupTimeoutMs\":5000},{\"kind\":\"Action\",\"nodeId\":\"sample\",\"stepId\":\"upilot.rendering.sample\",\"arguments\":" + arguments + ",\"timeoutMs\":" + timeout + ",\"cleanupTimeoutMs\":10000}]},\"finally\":{\"kind\":\"Sequence\",\"nodeId\":\"finally\",\"children\":[{\"kind\":\"Action\",\"nodeId\":\"exit\",\"stepId\":\"upilot.enter_edit_mode\",\"arguments\":{},\"timeoutMs\":120000,\"cleanupTimeoutMs\":5000}]} }],\"suite\":{\"group\":\"Rendering Diagnostics\",\"items\":[{\"selectionId\":\"sample\",\"caseId\":\"sample\",\"tier\":1000,\"inputs\":{}}]}}";
        }
    }
}
