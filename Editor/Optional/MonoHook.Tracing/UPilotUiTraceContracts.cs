// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using UnityEngine;

namespace CodingRiver.UPilot
{
    [Serializable]
    public sealed class UPilotUiTraceRequest
    {
        public string requestId;
        public string expectedServiceLifetime;
        public ulong[] targetInstanceIds;
        public string scope = "object";
        public string[] propertyNames;
        public bool captureCalls = true;
        public bool sampleDeltas;
        public double durationSeconds = 30;
        public double cleanupSeconds = 10;
        public bool onlyChanged;
        public bool includeUnknown = true;
        public bool captureStackTrace;
        public int stackTraceMaxFrames = 16;
        public int stackTraceSampleEveryN = 1;
    }

    [Serializable]
    public sealed class UPilotUiTraceCapability
    {
        public string propertyName, componentType, methodSignature, callReason;
        public bool managedCallSupported, sampledDeltaSupported;
    }

    [Serializable]
    public sealed class UPilotUiTraceCoverage
    {
        public string propertyName, methodSignature, callState, reason;
        public int targetCount;
        public int sampledTargetCount;
        public bool sampledDelta;
    }

    [Serializable]
    public sealed class UPilotUiTraceSnapshot
    {
        public string diagnosticSessionId, requestId, state, reason, startedAtUtc, endedAtUtc;
        public double captureDeadline, cleanupDeadline, remainingSeconds;
        public int targetCount, retainedHandleCount, sampleSliceOverruns;
        public long publishedEvents, rejectedEvents;
        public UPilotUiTraceRequest effectiveRequest;
        public UPilotUiTraceBudget effectiveBudget;
        public UPilotUiTraceCoverage[] coverage;
    }

    [Serializable]
    public sealed class UPilotUiTraceBudget
    {
        public int maxEventsPerSecond;
        public bool enableIngressBudget, enablePerObjectRateLimit;
        public int maxIngressEventsPerSecond, maxEventsPerObjectPerSecond;
    }

    [Serializable]
    public sealed class UPilotUiTraceExport
    {
        public UPilotUiTraceSnapshot diagnostic;
        public string exportedAtUtc;
        public string retentionCompleteness = "unknown";
        public string retentionNote = "Only events still retained in the shared bounded buffer. Consumption, clearing and other points may remove records.";
        public long firstRetainedSequence, lastRetainedSequence;
        public int sharedDroppedCount;
        public List<UPilotMonoHookEvent> events;
    }

    /// <summary>An explicitly registered safe getter and exact managed entrance. Registration never installs a Hook.</summary>
    public sealed class UPilotUiTraceProperty
    {
        public readonly string Name;
        public readonly Type ComponentType;
        public readonly MethodInfo Method;
        public readonly Func<UnityEngine.Object, object> Read;
        public readonly Func<object[], string> Requested;

        public UPilotUiTraceProperty(string name, Type componentType, MethodInfo method,
            Func<UnityEngine.Object, object> read, Func<object[], string> requested = null)
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            ComponentType = componentType ?? throw new ArgumentNullException(nameof(componentType));
            Method = method;
            Read = read ?? throw new ArgumentNullException(nameof(read));
            Requested = requested ?? (args => args.Length == 1 ? Encode(args[0]) : "");
        }

        // Whitelist only. Never invoke arbitrary user ToString or load an asset to describe a value.
        public static string Encode(object value)
        {
            if (ReferenceEquals(value, null)) return "null";
            if (value is bool flag) return flag ? "true" : "false";
            if (value is string text) return text;
            if (value is float f) return f.ToString("R", CultureInfo.InvariantCulture);
            if (value is int i) return i.ToString(CultureInfo.InvariantCulture);
            if (value is Vector2 v2) return "[" + Encode(v2.x) + "," + Encode(v2.y) + "]";
            if (value is Vector3 v3) return "[" + Encode(v3.x) + "," + Encode(v3.y) + "," + Encode(v3.z) + "]";
            if (value is Color c) return "[" + Encode(c.r) + "," + Encode(c.g) + "," + Encode(c.b) + "," + Encode(c.a) + "]";
            if (value is UnityEngine.Object obj) return obj == null ? "null" : "instance:" + UPilotEntityIds.ToWireId(obj).ToString(CultureInfo.InvariantCulture);
            throw new NotSupportedException("UI trace value encoder does not support " + value.GetType().FullName);
        }
    }
}
