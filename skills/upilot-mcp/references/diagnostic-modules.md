# Temporary complete C# diagnostics

Use `diagnostic_module` when the authorized task needs trusted complete C# source
against the current Editor or PlayMode context. Prefer a semantic tool or already compiled
helper when it expresses the task. This route is separate from Eval and Emit;
their errors never authorize switching to unrestricted source execution.

## Bind to the existing scene and session

1. Verify the exact project and fresh authoritative state. Discover the tool on the
   connected deployment; source availability does not establish runtime support.
   Preserve the mode needed by the task; module identity does not require entering
   PlayMode. Compilation rejects active compilation/import. Change mode only when needed
   for the current task, using supported tools without another user confirmation.
2. Call `diagnostic_module(action="status")` for `projectPath`, `domainGeneration`
   and `playSessionId`, then open an owned `execution_session`. Keep its `sessionId`.
   Domain and play-session identities are not Bridge `sessionId` or producerEpoch.
   A play-session ID also exists in EditMode and changes on mode transitions.
3. Compile once with an owned `moduleId`, complete source, exact `entryType`, those
   three identities in their `expected*` fields, and `allowFullCSharp=true`.
   Reuse existing authorization for trusted code execution; the explicit flag is
   not permission to expand the task. References are exact already-loaded type
   names, not external DLL paths or a dependency-cloning request.
4. Observe the same session/module with `action="status"`. Require the requested
   `compilationRevision`, `revision == compilationRevision`, matching `sourceSha256`
   and `entryType`, `compilationStatus="completed"` and no compilation error.
   A failed candidate can leave an older valid revision installed; do not run that
   older revision accidentally or resend compile because observation expired.
5. Run once with the same identities, `allowFullCSharp=true` and finite JSON in
   `argsJson`. Retain `invocationId`; subsequent status calls use the original
   session/module and must still describe that invocation. There is no invocationId
   request parameter and no need to run again to retrieve the result.
6. Close the owned module with the same identity fields and `allowFullCSharp=true`,
   then close its session. Inspect module `cleanupErrors`, `activeInvocation` and
   `compilerStillRunning`, plus session `activeAsyncOperations` and
   `asyncOperationsStillRunning`; verify owned objects/files separately. A changed
   domain invalidates old handles rather than authorizing cleanup in the new domain.

The entry has exactly one supported shape:

```csharp
public static string Run(CodingRiver.UPilot.DiagnosticModuleContext context, string argsJson)
// Or public static Task<string> Run(...), with the same parameter types.
```

Register owned resources on the main thread using `context.RegisterCleanup`,
`Track` or `SubscribeEditorUpdate`. Only registered resources participate in module
cleanup. Keep Unity API calls on the main thread and await incomplete work; never
block the Editor with Task waits.

## Results and limits

Compilation uses Unity's existing AssemblyBuilder and available metadata reader.
No compiler installation or automatic Analyzer/Generator workaround is supported.
Keep source/DLL hashes, exact revision, compiler messages and reference identities
as evidence. These module results do not replace WriteBatch compilation of package
or project scripts.

Compilation and invocation have fixed observation budgets. `MODULE_BUSY`, a lost
response or observation timeout does not prove physical work stopped. Observe the
original module; do not force replacement, renew its deadline or replay effects.
This is not a sandbox, rollback mechanism or arbitrary-code cancellation service.
Closing fences the entry and cleans registered resources; loaded DLLs remain until
normal Domain Reload. Do not force a Reload or restart to reclaim the quota.
