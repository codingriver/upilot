# Develop a Tracer Provider

Use the contracts and sample shipped with the exact UPilot package installed in the
target project. Resolve `io.github.codingriver.upilot` to its actual UPM package
root first (it may be a local package outside `Assets`); do not assume a repository
checkout or copy an unrelated installed version.

| Package-relative source | Use |
| --- | --- |
| `Samples~/MonoHookTracing/Editor/CustomValueHookPoint.cs` and its asmdef | Maintained Provider/binding/event example; inspect or import into the authorized project when a concrete starting example is needed |
| `Editor/Optional/MonoHook.Tracing.Contracts` | Public extension contracts and `UPilot.MonoHook.Tracing.Contracts.Editor` assembly |

## Assembly, discovery and identity

Place the Provider in an Editor-only assembly referencing
`UPilot.MonoHook.Tracing.Contracts.Editor`, with the optional-feature constraint
`!UPILOT_DISABLE_MONOHOOK_TRACING`. Use `[UPilotMonoHookPoint]` on a non-abstract
Provider class with a parameterless constructor. Do not register an alternate
hook manager or depend on internal controller classes.

For implicit identity, obtain the registry's ID using
`UPilotMonoHookPointIdentity.FromProviderType(typeof(YourProvider))`. For a long-lived
published Provider that must retain settings and event identity through class or
namespace renames, declare an explicit stable point ID. Use that same final ID in
published events. Compilation/discovery must not enable the point automatically.

## Bind exact managed methods

Prefer `UPilotMethodHookPointBase`: implement `CreateBindings` returning
`UPilotMonoHookBinding` instances and let the base own handles, installation-failure
cleanup and reverse-order uninstall. If overriding `UninstallCore`, call
`base.UninstallCore(context)` and release the Provider's own sink/resources.
Use `UPilotMonoHookPointBase` only when the method-binding base cannot express the
required Provider; retain the same owned-resource cleanup contract.

Match the target, replacement and original-call proxy return/parameter signatures
exactly. A static target uses the same parameter list; an instance target's static
replacement/proxy takes the declaring instance as the first `__this` parameter,
then the original parameters. Resolve overloads with explicit parameter types.
Use `MethodImplOptions.NoOptimization` on replacement/proxy methods and
`NoInlining` on owned sample targets to avoid an inlined call bypassing the Hook.
Inspect the installed contracts and sample before adapting code to a new signature.

Reject Native, InternalCall, Injected, abstract or open-generic targets, methods
without usable managed IL, duplicate physical ownership and failed safety-length
checks. Report Unsupported/Skipped reasons rather than bypassing these checks.

Keep `PassThrough` as the default. Preserve original arguments, return values,
exceptions and call count, and isolate tracing failures from the business call.
Declare interception support only for an explicitly designed Provider; implementing
that capability does not authorize selecting `Intercept`. Reject unsupported target
signatures or non-managed entrances instead of trying native/internal-call fallbacks.

## Publish bounded events

Use `context.EventSink.Publish` with `UPilotMonoHookEvent`; do not replace it with
direct `Debug.Log` trace output. Set the final `pointId`, `kind`, `phase` and useful
method/type and before/after values. For an actual instance, include available
object identity, hierarchy and scene context. The sink owns sequence/time, filters,
rate limits, stack sampling and optional Console output. Keep formatting, context
collection and event publication failures isolated from the original call; do not
retry the original call or change its exception/return result after a trace failure.

## Compile, discover and verify within scope

After a C#/asmdef change, use `upilot-mcp` for correlated compilation. Then read
Tracer status to verify that the exact point is discovered and inspect its support
result. A compiled/discovered Provider has not installed a Hook or proved pass-through.
If runtime tracing was requested, follow [the tracing workflow](monohook-tracing.md):
retain the baseline, select the exact point and bounded target, apply within scope,
exercise the authorized target once, and inspect both business behavior and trace
evidence. Restore the session's modified settings and verify installation state.
When only development was requested, report compilation/discovery and leave runtime
application unperformed; do not turn verification into implicit trace activation.
