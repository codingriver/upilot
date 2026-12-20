# Flow authoring teaching assets

These files explain one business contract in several authoring formats. They are
reference resources; installing this Skill does not install project Steps, register
C# sources or run tests. Read [the shared execution contract](../../references/automation-steps.md)
and the guide matching the artifact you are writing.

| Resource | Purpose |
| --- | --- |
| [ShippingFlowSteps.cs.txt](ShippingFlowSteps.cs.txt) | Complete quote and assertion Steps with typed arguments, pure parameter checks and declared output |
| [shipping.flow.json](shipping.flow.json) | Default native FlowPlan v2 case with two Selection input sets |
| [shipping.flow.yaml](shipping.flow.yaml) | The same native plan and data written in YAML |
| [shipping-invalid.flow.json](shipping-invalid.flow.json) | Deliberately invalid static parameter for source-validation diagnosis |
| [shipping-suite.flow.json](shipping-suite.flow.json) | Complete multi-Case Suite: single-quote data variants and a paired threshold-boundary Case |
| [shipping-suite.flow.yaml](shipping-suite.flow.yaml) | The same multi-Case Suite, selection order and data written in native YAML |
| [ShippingFlowPlanSources.cs.txt](ShippingFlowPlanSources.cs.txt) | Complete pure C# builder and an explicit Flow Runner source declaration |
| [shipping-control.flow.json](shipping-control.flow.json) / [YAML](shipping-control.flow.yaml) | Native If branches and a zero-body loop selection; default selections are ordinary success scenarios |
| [shipping-control-limit.flow.json](shipping-control-limit.flow.json) / [YAML](shipping-control-limit.flow.yaml) | Deliberate loop-limit execution failure after two iterations; demonstrates currentIteration binding |
| [shipping-policy.flow.json](shipping-policy.flow.json) / [YAML](shipping-policy.flow.yaml) | Capture-first Case with a narrow log policy and explicit expected-error declaration |
| [shipping-ci.job.json](shipping-ci.job.json) | Complete official CI job envelope embedding exactly shipping.flow.json; not a Flow Runner source file |

The teaching quote is `subtotal >= freeFrom ? 0 : baseFee`, using integer minor
currency units. The sample policy requires `baseFee <= freeFrom`. With
`baseFee=800` and `freeFrom=10000`, the independent expected results are:

| Selection | Subtotal | Expected fee |
| --- | ---: | ---: |
| `shipping/below` | 9999 | 800 |
| `shipping/threshold` | 10000 | 0 |

The Case binds its subtotal and expected inputs into Steps, and binds the quote's
`fee` output to the assertion's `actual`. Both Steps have schema-valid static values
for required fields; bindings override them. The future output is deferred during
static parameter checking and validated by the executor before the assertion runs.
Neither Step acquires a transient resource, so the Case has an empty Finally.
Real resource-owning cases need their actual owned cleanup.

Use [Case design](../../references/flow-case-authoring.md) to decide whether an input
variant reuses a Case or needs a different business scenario. Use
[Suite composition](../../references/flow-suite-authoring.md) for the complete
multi-Case walkthrough, grouping, isolation and selected-plan execution. The Suite
uses the same two teaching Step IDs; installing it adds no Step implementations or
business state. Its own Case/node/Selection identities and inputs are documented in
that guide. Choose the single-Case or Suite artifact deliberately to avoid duplicate
business coverage when scanning or composing sources.

Use [native control flow](../../references/flow-control-flow-authoring.md) for the
If/BoundedLoop examples. The `shipping-control-limit` file is a separate runtime
negative case: exhausting a loop while its predicate is true produces
`FLOW_LOOP_LIMIT_EXCEEDED`. Keep it out of a passing smoke selection. The
`shipping-invalid` file instead checks invalid static parameters without execution.
Do not select every teaching source together: examples overlap and some deliberately
fail at different boundaries.

Use [policies and fixtures](../../references/flow-policies-fixtures.md) to adapt
Capture/log/expected-error settings or a supported shared fixture; use the actual
project configuration identity when an execution policy requires one. Use
[run control](../../references/flow-run-control.md) for Pause/Resume/SingleStep and
[CI and reports](../../references/flow-ci-reports.md) for the complete CI envelope,
exit classification and declared JUnit artifact selection. A `.job.json` envelope
has `flowPlan` inside it; it is not itself a `.flow.json` plan.

To adapt these assets deliberately:

1. Inspect the project's compiled Step catalog first. Reuse existing business and
   assertion Steps wherever they already express the required behavior.
2. If these teaching implementations are needed, copy `ShippingFlowSteps.cs.txt`
   into a project Editor assembly as `ShippingFlowSteps.cs`, with the actual UPilot
   assembly references. Replace the teaching quote formula with the real business
   entry point before claiming project business coverage. Keep expected values as
   independent test data.
3. Obtain a verified Unity compile and inspect registration/metadata for the two IDs.
   A Skill installation or text review is not compilation evidence.
4. Choose one orchestration format. Copy the JSON by default, or its equivalent YAML,
   under the configured case root as `.flow.json` / `.flow.yaml`. The files in the
   Skill directory are not automatically inside the default `Assets` scan root.
5. Use the [JSON](../../references/flow-json-authoring.md) or
   [YAML](../../references/flow-yaml-authoring.md) guide's official validation request.
   Keep the deliberately invalid file separate from ordinary run selections; it is
   for a negative validation check, not an expected passing business case.
6. Only when programmatic construction is useful, copy the C# source text into the
   Editor assembly as a `.cs` file, compile and follow the
   [C# guide](../../references/flow-csharp-authoring.md). Do not install both a file
   and a C# source and select them all unless duplicate business execution is intended.

The JSON and YAML describe the same native v2 plan. The C# default builder constructs
that plan without reading files or running Steps. None requires NUnit attributes.
Concise action YAML is a separate authoring form with a dedicated importer; renaming
it to `.flow.yaml` does not turn it into this native plan.

These are authored teaching resources. Text, JSON/YAML equality and API-shape checks
do not establish a Unity compile, an official successful validation or a business run.
Report those results only from their actual corresponding evidence.

For existing events, a zero-hit control and a Case-owned timing session, use [scoped observations](scoped-observations.flow.json) with the [scope and prerequisites](../../references/scoped-tracing.md).
