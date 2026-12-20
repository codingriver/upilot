# Bounded performance capture

Use this workflow for an authorized measurement of a defined Unity workload. Read
[common.md](common.md) for project identity and ownership. Inspect the current
`unity_profiler_capture_start/status/stop` schemas. Select only mode changes, workload
execution or other tools needed for the measurement under standing task authorization,
without another user confirmation; honor explicit read-only/no-replay restrictions.

## Define the measurement

Record the exact project, Unity/package version, Editor mode, scene, workload and
warm-up conditions. For rendering questions also retain the pipeline, resolution,
quality and synchronization settings. Choose a short duration, narrow markers and
an explicit sampling stride appropriate to the question before starting.

| Start parameter | Current behavior |
| --- | --- |
| `durationSec` | Omitted/null uses project configuration, initially 30 seconds. Explicit values are clamped to 1–3600 seconds and frozen at start. |
| `sampleEveryFrames` | Sampling stride, clamped to 1–600. |
| `markerNames`, `markerNameRegex`, `maxMarkers` | Select discovered recorder markers; `maxMarkers` defaults to 64 and is clamped to 0–256. Prefer a finite explicit list. |
| `includeDefaultAiMarkers` | Defaults true and adds matching AI/NavMesh/Animator markers. Set false when unrelated to the requested measurement. |
| `captureMode` | Only `lowOverhead` is supported. |
| `maxSamples` | Defaults to 4096, clamped to 1–16384; marker count can further reduce the effective capacity. |
| `telemetryTypeName`, `telemetryMethodName` | Optional compiled static parameterless method sampled on the main thread. It must be bounded and read-only; the capture tool does not compile it. |
| `baselineJsonPath` | A comparison input, not proof that conditions match; see the current comparison limitation below. |
| `outputDirectory`, `title` | Prefer the default project output directory and a descriptive title. Preserve returned paths. |

Marker discovery happens inside capture setup. Do not invent a separate marker
discovery API or assume names are available across Unity versions. Inspect
`requestedMarkerPatterns`, `selectedMarkers`, `markerDiscoverySource`,
`unavailableCounters` and `limitations` in the actual result.

## Start once and observe the original capture

1. Check the intended project's connection and any known active capture receipt.
   If a start reports an existing running capture, preserve that result; do not stop
   another owner's capture to make room.
2. Start once with the chosen bounds and retain the returned `captureId`.
3. Query `unity_profiler_capture_status(captureId=...)`. Keep observations read-only
   and avoid changing focus, mode or workload unless that is part of the authorized
   experiment. Status omits raw samples; detailed data belongs to the report files.
4. Let the fixed duration end, or call `unity_profiler_capture_stop(captureId=...)`
   once when early termination of this capture is needed. Duration expiry produces
   `Completed`; explicit early stop produces `Stopped`.
5. Inspect terminal status, sample availability, limitations and returned
   `jsonPath`/`csvPath` before reporting a measurement. A terminal status without
   successfully written files does not establish complete persisted evidence.

Start and stop are registered as non-idempotent. After an uncertain response,
observe the original ID instead of replaying the command. This API exposes a
capture ID, not a Console Capture `ownerToken`; do not mix those ownership models.

The current collector is domain-local. Domain Reload can lose its in-memory
capture; a missing capture is not a resumable session. Hard reset disposes owned
recorders without generating the normal report. Preserve existing evidence and
report interrupted coverage rather than starting another capture as a continuation.

## Verify an IMGUI scroll sample

Identify the exact window and record its repaint counter and scroll offset before input.
Count new `EventType.Repaint` events by enum value, not `ToString()` (aliases can differ).
Verify the offset changes when scrolling away from a boundary. Focus alone proves neither
repaint nor movement; if either observation is missing, check the sampler before blaming
focus or reporting a slow frame. Attribute time only to CPU samples or timed scopes matched
to the observed frame. A Flow Step's elapsed time is not per-frame CPU time.

## Read availability and measurement cost

- PlayMode uses `samplingClock=UnityFrame`. EditMode uses
  `ThreadingTimer60HzToEditorUpdate`, capped at 60 Hz before the stride. They are
  different sampling conditions, not interchangeable frame measurements.
- Read `sampleCount`, `droppedSamples`, `actualSamplesPerSec` and
  `droppedWindowTelemetry`. Reaching capacity drops later samples; it does not
  extend duration. No samples cannot establish that the workload has no cost.
- Generic counters suppressed by `lowOverhead` may leave numeric fields at zero.
  Use `selectedCounters`, `suppressedCounters` and `unavailableCounters` to decide
  what was measured. Component inventory fields at `-1` were not sampled.
- Check `allocationMeasurementAvailable` and `allocationMeasurementSource`.
  An unavailable allocation measurement is not zero allocation. Report telemetry
  failures using `telemetryErrorCount` and `lastTelemetryError`.
- Summaries provide averages, maxima and percentiles; `topMarkers` contains up to
  20 entries. Recorder aggregates are not per-thread Timeline trees. Window
  attribution requires instrumented window telemetry scopes, and rendering-pass
  attribution is limited to markers actually selected and available.
- Keep `discoveryMs`, `startupMs`, `serializationMs`, `collectorMs` and available
  `collectorAllocatedBytes` separate from business workload metrics. The current
  detector flags collector P95 of at least 1 ms or 10240 allocated bytes. A false
  `observerEffectDetected` still has `observerEffectVerification=unverified`;
  recorder instrumentation cost is not fully measured by that flag.

## Compare without overstating confidence

For before/after analysis, retain both original capture IDs and reports and match
the workload, versions, mode, machine conditions, warm-up, marker selection,
sampling settings and duration. Describe any difference and dropped/unavailable
measurements. A manually calculated percentile delta is descriptive evidence,
not proof that a code change caused it or that an acceptance budget passed.

The current implementation initializes `comparableBaseline` to false and exposes
no public workflow that verifies and sets it. Its built-in comparator therefore
withholds comparison even when `baselineJsonPath` is supplied, reporting that
observer effect and matching control conditions have not been verified. Report
that limitation; do not promise a generated comparison, set internal flags through
reflection or label an external calculation as the tool's verified comparison.

Default artifacts are under `Logs/UPilot/Diagnostics/Profiler`. Follow
[evidence-retention.md](evidence-retention.md) when evidence must survive expiry.

For out-of-process Profiler launch, read **Profiler Out-of-Process Acceptance** in
[safety.md](safety.md). The observed Unity 6 hang is a workflow risk, not a claim
that every Unity version is defective. Do not launch `ShowProfilerOOP` without the
required verified launch/close fixture, guess a CLI workaround, or automatically
restart Unity. If the Editor stops advancing, use the existing Hang workflow in
[diagnostics.md](diagnostics.md). Ordinary authorized structured capture does not
require opening the out-of-process Profiler.

## Round timing tables

In every performance or timed-point report, identify the comparable population, unit and denominator (per call, root invocation, moving repaint, frame or recorder sample). Separate warmup, baseline, candidate and unrelated runs. With 1–3 measured rounds show every round's mean and N; with 4+ show only rounds 1, 2 and 3 and link the separate complete CSV for rounds 1..R. Never inline that long table. Pool **all** valid samples for the overall mean, N, nearest-rank P95 and maximum. Do not average means/percentiles. Do not turn an unknown round into round 1 or incomplete coverage into zero. With aggregate-only evidence show the supported statistics and mark unavailable P95. Tracer hits are counts, not duration samples; nested inclusive timings cannot be summed.

Prefer the generated Markdown and sibling CSV. Standalone Profiler reports expose `artifacts.timingReportPath`; time-valued counters use raw recorder samples, not an inferred display-frame count. No extra profiler, Step or compile is needed to re-export recorded results. For project-specific round evidence publish an ordinary verified Flow JSON artifact of kind `performance.timings`, for example:

```json
{"version":1,"runId":"<actual Case run ID>","populations":[{"scenario":"candidate / steady scroll","unit":"ms/moving repaint","rounds":2,"coverage":"Complete","points":[{"name":"list.draw","samples":[{"round":1,"duration":3.1},{"round":2,"duration":3.4}]}]}]}
```

Use distinct populations for different units/conditions. For unknown round identity use `rounds:0` and sample `round:0`. A declared point with no samples has N=0 and no measured duration. The portable format is a report input, not a new Flow Step or an instruction to install a probe. Keep raw evidence and include failed/incomplete export status rather than publishing a broken link.
