using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using CodingRiver.UPilot.Flow.Core;
using CodingRiver.UPilot.Flow.Yaml;
using NUnit.Framework;

namespace CodingRiver.UPilot.Flow.Tests
{
    public sealed partial class FlowV2OwnerBoundaryTests
    {
        private const string NativeWaitId = "upilot.wait_seconds";
        private const string YamlRecordId = "fixture.yaml-record", YamlProbeId = "fixture.yaml-probe";
        private const BindingFlags RuntimeBinding = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

        // Resolve the real Editor/YAML boundaries without adding Unity dependencies to Core.Tests.
        // Missing modules fail explicitly; no local wait, parser, compiler or runner substitutes them.
        private static Type YamlRuntimeType(string name)
        {
            var found = AppDomain.CurrentDomain.GetAssemblies().Select(item => item.GetType(name, false)).Where(item => item != null).ToArray();
            Assert.That(found, Has.Length.EqualTo(1), "The actual loaded runtime type is required: " + name);
            return found[0];
        }

        private sealed class YamlDelayScenario
        {
            internal readonly List<NativeWaitCall> Waits = new();
            internal readonly List<string> Business = new();
            internal readonly HashSet<string> Instances = new(StringComparer.Ordinal);
            internal int Probes;
            internal Func<int, bool> Probe = _ => true;
            internal Action AfterLongWaitRunning;
            private readonly IFlowStepRegistry _native;
            private readonly FlowStepDescriptor _waitDescriptor;
            private readonly MethodInfo _enterCallback;

            internal YamlDelayScenario()
            {
                var waitType = YamlRuntimeType("CodingRiver.UPilot.Flow.WaitSecondsStep");
                var registryType = YamlRuntimeType("CodingRiver.UPilot.Flow.FlowStepDiscovery");
                var constructor = registryType.GetConstructor(RuntimeBinding, null, new[] { typeof(IEnumerable<Type>) }, null);
                Assert.That(constructor, Is.Not.Null);
                object nativeRegistry = constructor.Invoke(new object[] { new[] { waitType } });
                _native = (IFlowStepRegistry)registryType.GetProperty("CoreRegistry", RuntimeBinding).GetValue(nativeRegistry);
                Assert.That(_native.TryGet(NativeWaitId, out _waitDescriptor), Is.True);
                Assert.That(_waitDescriptor.typeIdentity, Is.EqualTo(waitType.AssemblyQualifiedName));
                Assert.That(_waitDescriptor.implementationRevision, Is.EqualTo(waitType.Module.ModuleVersionId.ToString("D")));
                Assert.That(((IFlowStepPhaseRegistry)_native).TryGetPhaseProtocolVersion(NativeWaitId, out int protocol) && protocol == 1, Is.True);
                _enterCallback = YamlRuntimeType("CodingRiver.UPilot.Flow.FlowExecutionService")
                    .GetMethod("EnterCoreCallback", RuntimeBinding);
                Assert.That(_enterCallback, Is.Not.Null);
            }

            internal IDisposable Enter(IFlowExecutor executor, bool writable) =>
                (IDisposable)_enterCallback.Invoke(null, new object[] { executor, writable, null });

            internal IEnumerable<FlowStepRegistrationCandidate> Register(Fixture fixture)
            {
                yield return new FlowStepRegistrationCandidate(NativeWaitId, _waitDescriptor, true,
                    () => new NativeWaitBoundary(fixture, this, (IFlowPhasedStep)_native.Create(NativeWaitId)),
                    _waitDescriptor.hasMetadata ? () => _waitDescriptor.metadata : (Func<FlowStepMetadata>)null, 1);
                foreach (bool probe in new[] { false, true })
                {
                    bool observation = probe;
                    string id = observation ? YamlProbeId : YamlRecordId;
                    yield return new FlowStepRegistrationCandidate(id, new FlowStepDescriptor {
                        stepId = id, typeIdentity = typeof(YamlDelayObservation).AssemblyQualifiedName,
                        implementationRevision = Revision, timeoutSeconds = 120, pollIntervalSeconds = .001,
                    }, true, () => new YamlDelayObservation(fixture, this, observation), () => new FlowStepMetadata {
                        argumentEncoding = "json", argumentSchema = "{\"type\":\"object\"}", readOnly = observation,
                        recoverySupport = "checkpoint", outputSchema = observation
                            ? "{\"type\":\"object\",\"properties\":{\"exists\":{\"type\":\"boolean\"}},\"required\":[\"exists\"],\"additionalProperties\":false}" : "{}",
                    }, 1);
                }
            }

            internal FlowCompileResult Import(string yaml, IFlowStepRegistry registry, IFlowPlanValidationHost host)
            {
                var source = FlowYamlImportSource.FromText(yaml, "Tests/YamlDelayRuntime.yaml");
                var options = new FlowYamlImportOptions(1000000L,
                    new Dictionary<string, string>(StringComparer.Ordinal) { ["record"] = YamlRecordId, ["wait"] = NativeWaitId },
                    YamlProbeId, 1000, 1000, 1,
                    fixtureBinding: null, allowUndeclaredFixtureBinding: false);
                var result = new FlowYamlPlanImporter(registry, host).Import(source, options);
                Assert.That(result.Ok, Is.True, string.Join("; ", result.Diagnostics.Select(item => item.Code + ":" + item.Message)));
                return result.Compilation;
            }
        }

        private sealed class NativeWaitCall
        {
            internal string Instance, Arguments;
            internal int Polls, RunningPolls, Cancels, Cleanups;
        }

        // Instrument the existing production registration/adapter. Only the official callback
        // scope is supplied by the isolated host; all timing/checkpoint/Poll behavior stays native.
        private sealed class NativeWaitBoundary : IFlowPhasedStep
        {
            private readonly Fixture _fixture;
            private readonly YamlDelayScenario _scenario;
            private readonly IFlowPhasedStep _native;
            private NativeWaitCall _call;
            internal NativeWaitBoundary(Fixture fixture, YamlDelayScenario scenario, IFlowPhasedStep native)
            { _fixture = fixture; _scenario = scenario; _native = native; }
            public string Validate(string run, string instance, string context, string arguments)
            { using (_scenario.Enter(_fixture.Executor, false)) return _native.Validate(run, instance, context, arguments); }
            public void Execute(string run, string instance, string context, string arguments)
            {
                Assert.That(_scenario.Instances.Add(instance), Is.True, "The native wait occurrence must Execute once.");
                _call = new NativeWaitCall { Instance = instance, Arguments = arguments }; _scenario.Waits.Add(_call);
                using (_scenario.Enter(_fixture.Executor, true)) _native.Execute(run, instance, context, arguments);
            }
            public string Poll(string run, string instance, string context, string arguments)
            {
                string result;
                using (_scenario.Enter(_fixture.Executor, false)) result = _native.Poll(run, instance, context, arguments);
                _call.Polls++;
                if (FlowJsonSchema.Property(FlowJsonCodec.ParseObject(result), "status")?.Value == "Running")
                {
                    _call.RunningPolls++;
                    if (FlowJsonSchema.Property(FlowJsonCodec.ParseObject(arguments), "seconds")?.Value == "60") _scenario.AfterLongWaitRunning?.Invoke();
                }
                return result;
            }
            public string GetError(string run, string instance, string context, string error, string arguments)
            { using (_scenario.Enter(_fixture.Executor, false)) return _native.GetError(run, instance, context, error, arguments); }
            public void Cancel(string run, string instance, string context, string arguments)
            { _call.Cancels++; using (_scenario.Enter(_fixture.Executor, true)) _native.Cancel(run, instance, context, arguments); }
            public string Cleanup(string run, string instance, string context, string arguments)
            { _call.Cleanups++; using (_scenario.Enter(_fixture.Executor, true)) return _native.Cleanup(run, instance, context, arguments); }
            public string Restore(string run, string instance, string context, string arguments)
            { using (_scenario.Enter(_fixture.Executor, true)) return _native.Restore(run, instance, context, arguments); }
            public void ExecuteCommittedPhase(FlowCommittedPhase phase)
            { using (_scenario.Enter(_fixture.Executor, true)) _native.ExecuteCommittedPhase(phase); }
        }

        // Controlled predicate/business observations feed the actual importer, reducer and owner.
        // They have no executor/timer/runner of their own and cannot modify native wait behavior.
        private sealed class YamlDelayObservation : IFlowPhasedStep
        {
            private readonly Fixture _fixture;
            private readonly YamlDelayScenario _scenario;
            private readonly bool _probe;
            internal YamlDelayObservation(Fixture fixture, YamlDelayScenario scenario, bool probe)
            { _fixture = fixture; _scenario = scenario; _probe = probe; }
            public string Validate(string run, string instance, string context, string arguments) => "{\"ok\":true}";
            public void Execute(string run, string instance, string context, string arguments)
            {
                Assert.That(_scenario.Instances.Add(instance), Is.True);
                if (_probe)
                {
                    bool exists = _scenario.Probe(++_scenario.Probes);
                    _fixture.Executor.PublishOutput(run, instance, "exists", exists ? "true" : "false");
                }
                else _scenario.Business.Add(FlowJsonSchema.Property(FlowJsonCodec.ParseObject(arguments), "displayName").Value);
                _fixture.Executor.SaveCheckpoint(run, instance, "{\"done\":true}");
            }
            public string Poll(string run, string instance, string context, string arguments) => "{\"status\":\"Succeeded\"}";
            public string GetError(string run, string instance, string context, string error, string arguments) => "{}";
            public void Cancel(string run, string instance, string context, string arguments) { }
            public string Cleanup(string run, string instance, string context, string arguments) => "{\"status\":\"Succeeded\"}";
            public string Restore(string run, string instance, string context, string arguments) => "{\"status\":\"Restored\"}";
            public void ExecuteCommittedPhase(FlowCommittedPhase phase) => throw new InvalidOperationException("No native phase was requested by this observation.");
        }






    }
}
