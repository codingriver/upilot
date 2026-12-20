# Author native branches and bounded loops

Read [the shared execution contract](automation-steps.md), [Case design](flow-case-authoring.md)
and the [JSON guide](flow-json-authoring.md) first. These controls belong to the
native FlowPlan v2 document. The compiler validates them and the original executor
evaluates them; a client does not interpret predicates or run an Action loop.

## Choose the correct complete example

The [normal JSON example](../assets/flow-authoring/shipping-control.flow.json) and
its [equivalent YAML](../assets/flow-authoring/shipping-control.flow.yaml) contain:

| Selection | Authored behavior | Expected business behavior |
| --- | --- | --- |
| `shipping-control/below` | Quote 9999, choose the paid-fee assertion | Expect 800 |
| `shipping-control/threshold` | Quote 10000, choose the free-fee assertion | Expect 0 |
| `shipping-control/skip-loop` | Evaluate `repeat: false` before the loop body | Execute zero body Actions |

`expectFree` is independently specified test data. The Case does not select its
expected branch from the quote's actual fee. A defect returning the wrong fee must
fail the chosen assertion rather than choose a matching expectation.

The separate [limit JSON example](../assets/flow-authoring/shipping-control-limit.flow.json)
and [limit YAML](../assets/flow-authoring/shipping-control-limit.flow.yaml) are
**intentional runtime failure examples**. Their only Selection has `repeat: true`.
If both quote/assert pairs succeed within budget, the two allowed body iterations
complete and the original owner reports `FLOW_LOOP_LIMIT_EXCEEDED`. This is not a
passing smoke case or an automatic retry policy. Keep the negative source out of
ordinary passing selections and run it only when that failure behavior is requested.

All examples reuse [the existing teaching shipping Steps](../assets/flow-authoring/ShippingFlowSteps.cs.txt).
Those text resources are not automatically compiled or registered by Skill
installation. Neither Step owns a transient resource, so their Case Finally trees
are empty. Real project tests must call their actual business implementation.

## Branch on a typed pure predicate

An `If` node has `kind`, `nodeId`, `predicate`, mandatory `then` and optional `else`.
Both branches are control nodes, including an Action or a Sequence. A false
predicate with no `else` executes neither branch. For example:

```json
{
  "op": "eq",
  "left": { "input": { "name": "expectFree" } },
  "right": { "literal": true }
}
```

Declare `expectFree` as a boolean in the Case's `parametersSchema`. Do not write
`"expectFree == true"`, embedded C#, YAML expressions or method names. The complete
example places `branch-quote` before the If; both possible assertions can therefore
bind its `/fee` output using `currentCase`.

Each predicate operand is an object containing exactly one of `literal`, `input`
or `output`, with the same typed shapes as Action bindings. An output operand needs
`nodeId`, `scope` and a JSON pointer `path`, such as `/fee`, whose concrete type is
declared by the producer's output schema.

| Predicate shape | Accepted meaning |
| --- | --- |
| `eq`, `ne` with `left` / `right` | Compatible supported scalar values: string, boolean, integer, number or null |
| `lt`, `le`, `gt`, `ge` with `left` / `right` | Compatible numeric values |
| `and`, `or` with `args` | Between 2 and 64 child predicates |
| `not` with `arg` | One child predicate |

An integer may feed a number expectation. A string containing digits is not a
numeric operand. Objects and arrays are not scalar predicate comparisons. Missing,
uncommitted, failed or invalidly scoped output is a diagnostic/failure, not an
implicit `false` value. Never use a missing producer as a condition fallback.

## Bound a while-style condition explicitly

`BoundedLoop` accepts `nodeId`, positive `maxIterations` (1 through 10000), optional
`probe`, mandatory `predicate` and `body`, optional positive `timeoutMs`, and optional
boolean `finalProbeOnLimit`. Its order is:

1. Run the current iteration's probe, if present.
2. Evaluate the predicate. False ends the loop without executing that body.
3. When true, run the body, then advance under the original owner and bounds.

The examples omit a probe and compare the boolean Case input `repeat` with `true`.
The normal source supplies false and performs zero body Actions. The separate
negative source supplies true and cannot make that immutable input false from its
body. It reaches the explicit two-iteration bound if no earlier failure intervenes.
The quote/assert Actions in each body use the current iteration's quote output.

`maxIterations` is a safety limit, not a request to perform N iterations and succeed.
With `finalProbeOnLimit: false` (the default), completing the last permitted body
reaches the limit failure immediately. With `finalProbeOnLimit: true`, the owner
allows one last probe and predicate at iteration index `maxIterations`; false ends
successfully, while true still fails the limit. That last check never executes
another body. It matters when the last permitted body may have made the observed
condition false.

For a real poll-and-act scenario, use a registered read-only probe that reports
the actual condition and a body that performs the requested business action. Keep
the observation, state change and expected outcome explicit. A failed assertion
does not mean a false loop condition; it fails that Action and follows the normal
failure/Finally contract.

## Require an explicitly read-only probe

Every Action under a probe tree must declare `metadata.readOnly=true`. This is a
provider contract, not a sandbox inferred from the Step name or implementation.
The existing teaching `example.shipping.quote` and `example.shipping.assert_fee`
inherit `FlowJsonStepBase`, whose metadata declares `readOnly=false`; neither can
be placed in `probe`, even though the teaching calculation acquires no resource.
The compiler rejects that use with `FLOW_PROBE_REQUIRES_READONLY`.

One available read-only Step is `upilot.assert_output.integer`. Its arguments
require `op`; its required bound inputs are integer `actual` and `expected`; it
publishes boolean `matched`. The following loop fragment uses the same declared
`subtotal` parameter as the teaching Cases:

```json
{
  "kind": "BoundedLoop",
  "nodeId": "probe-example-loop",
  "maxIterations": 2,
  "probe": {
    "kind": "Action",
    "nodeId": "probe-example-invariant",
    "stepId": "upilot.assert_output.integer",
    "arguments": { "op": "ge" },
    "bindings": {
      "actual": { "input": { "name": "subtotal" } },
      "expected": { "literal": 0 }
    },
    "timeoutMs": 1000,
    "cleanupTimeoutMs": 1000
  },
  "predicate": {
    "op": "eq",
    "left": { "output": { "nodeId": "probe-example-invariant", "scope": "currentIteration", "path": "/matched" } },
    "right": { "literal": false }
  },
  "body": { "kind": "Sequence", "nodeId": "probe-example-body", "children": [] }
}
```

This fragment demonstrates a declared read-only probe and its typed predicate
binding. For a nonnegative subtotal the invariant succeeds with `matched=true`,
so the predicate is false and the body is skipped. It does not wait for a shipping
service to become ready. To observe readiness, select or implement a genuine
read-only status Step with that explicit output contract; do not turn assertion
failure into a successful observation or falsify metadata. Place the fragment in
a complete Case with a suitable budget and globally unique node IDs before use.

## Preserve producer scope and dominance

- Use `currentCase` for an earlier producer outside loops that dominates its
  consumer in the same Case phase. It may precede the If or appear earlier in
  the consumer's own branch. A producer before a loop may also be read inside it.
- Use `currentIteration` for an earlier probe/body producer belonging to the same
  containing loop and exact current activation/iteration. The loop example binds
  `repeat-assert.actual` to `repeat-quote` at `/fee` with this scope.
- A body's later producer cannot feed that iteration's earlier predicate. A branch
  producer is not available after the If, even when both branches happen to publish
  similar values. Loop-local producers do not escape after the loop or into a nested
  loop with a different owner scope.
- Normal and Finally have separate producer dictionaries. Do not bind Normal output
  into Finally or use another Case's output as a setup shortcut. An Action declared
  `allowSkipped:true` cannot serve as a required producer.

All `nodeId` values remain globally unique across every Case and both phases.
Repeating a loop body creates distinct executor-owned occurrences, not new authored
node IDs. The owner resolves exact committed outputs after verified cleanup; clients
must not guess occurrence IDs or read the latest output by node name.

## Budget every possible path

An Action reserves execution timeout plus cleanup timeout. A Sequence sums children;
an If reserves the larger branch. With no loop timeout, a loop reserves
`maxIterations * (probe + body)`, plus a final probe when enabled. With `timeoutMs`,
the compiler caps that natural reserve by the loop timeout plus the largest Action
cleanup reserve in its probe/body. The original Case/Suite deadlines still apply;
timeouts, pauses and observation do not grant a fresh loop budget.

The teaching plans declare caps of 500000 ms (normal) and 200000 ms (loop-limit).
Each quote/assertion reserves 1000 ms execution plus 1000 ms cleanup. Budget both
branches and the bounded loop even for a Selection whose predicate is false. Add the
frozen [Case, Finally, dispatch and report reserves](flow-suite-authoring.md); use the
official compiler estimate for the selected project, not a historical tutorial total.

## Validate and report controls honestly

All definitions and both branches are compiled, including the unexecuted loop
body. A false condition does not exempt malformed fields, invalid Step metadata,
bad static arguments or output references from validation. Known selected effective
parameters are checked; future outputs retain their deferred checks until the
original executor resolves them before the consumer.

Use the source validator on the exact selected source, retain diagnostics and the
returned frozen plan/hash, then use the official one-start workflow only when a
run is requested. Test branch choice, zero-body behavior and intentional limit
failure as distinct outcomes. Preserve original run/operation identities and check
Finally, resource release, evidence and reporting independently. JSON/YAML parse
equality and this teaching budget calculation do not prove Unity compilation,
official validation or an actual business run.
