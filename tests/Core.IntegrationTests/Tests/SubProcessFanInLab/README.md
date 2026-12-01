# SubProcessFanInLab

**Issue:** burgan-tech/vnext#1259 (source: burgan-tech/vnext-client-sdk-core#54) — a SubProcess (`P`) child's
end never reached its parent: the correlation was closed and nothing else happened. A fan-in gate — an
automatic transition whose rule counts the parent's ended children — therefore never opened, and a child that
reported through a parent transition got `409 Instance:100031`, because the gate parks the parent Busy.

The fix is opt-in: a waiting state names the SubProcess child flows it waits on in `wakeOnSubProcessEnd`, and
the end of such a child re-evaluates that state's automatic transitions (runtime doc:
`docs/architecture/subflow-execution.md` § SubProcess fan-in wake in vnext).

## The pattern it pins

The parent starts one child per item (a FanOut over `$.items` with an async SubProcess task as the inner
task), then waits in the gate state `spf-waiting`, which declares `wakeOnSubProcessEnd: ["spf-child"]`. The
gate's automatic transition `all-done` carries the rule `SpfAllSettledRule`:

```csharp
var expected = GetPropertyValue<int>(context.Instance?.Data, "expected", 0);
if (expected <= 0) return false;
var children = await context.Related.SubCorrelationsAsync("spf-child");   // correlation rows only: no child read, no cap
return children.Count >= expected && children.All(child => child.CorrelationCompleted);
```

`expected` comes from the start body, so a child whose start failed (no correlation) keeps the gate shut
instead of opening it early. Completed, faulted and cancelled children all count as ended; a gate that wants
"every child completed" checks `TerminalOutcome` too. `SubCorrelationsAsync` is used rather than `SubsAsync`,
which reads each child and stops at `MaxResolutionsPerContext` (10 by default) — the 12-child test would never
open with it.

## What it pins

| Test | Asserts |
|---|---|
| `TheLastChildToFinish_OpensTheParkedGate` | `spf-parent` with 3 children rests Busy in `spf-waiting` (the gate holds only automatic transitions). After the third child finishes the parent reaches `spf-collected` (C) with exactly one `all-done` in its history. |
| `ChildrenEndingConcurrently_OpenTheGateExactlyOnce` | 12 children finished in parallel (more than the 10-resolution cap): every finish is accepted, the gate opens, `all-done` runs exactly once. |
| `ChildrenEndingWhileTheParentStillSpawns_DoNotStallTheGate` | 8 children, each finished the moment it exists — while the parent's start chain is still spawning the rest and moving into the gate. The gate still opens, once (the owner's rest re-check covers the ends a wake deferred while the start chain owned the parent). |
| `FaultedAndCancelledChildren_CountAsEnded` | One child finishes, one faults (`boom`, a throwing task), one is cancelled (reserved `cancel`); the gate opens. |
| `AGateWithAManualExit_RestsActive_AndOpensWhenTheLastChildEnds` | `spf-mixed-parent`: the gate also has a manual `abort`, so the parent rests Active. After the first of two children ends it is still Active in the gate (rule false); after the second it reaches `spf-collected`. |
| `AGateThatDidNotOptIn_StaysShut` | `spf-unwatched-parent`: the same gate without `wakeOnSubProcessEnd`. Both children end; the parent stays parked Busy in `spf-waiting`, exactly as before #1259. |
| `AParentWaitingOnNothing_IsUnaffected` | `spf-idle-parent` rests Active in `spf-idle` (manual `close` only). Its child's end changes nothing: same state, same status, same transition history. |
| `AReportThroughANormalParentTransition_IsRefusedWhileTheGateIsParked` | The consumer's hand-built report: a `$self` shared transition `report` on the parked parent answers 409 `Instance:100031`. By design, before and after #1259 — the supported fan-in is the automatic transition the child's end re-evaluates. |

## Flows

- `core/Workflows/subprocess-fan-in-lab/` (version `1.0.1`) — `spf-child`, `spf-parent`, `spf-mixed-parent`,
  `spf-unwatched-parent`, `spf-idle-parent`; regenerate with `build-subprocess-fan-in-lab.py` after editing
  `src/*.csx` (bump `VERSION`: publish is version-immutable).
- `core/Tasks/subprocess-fan-in-lab/` — `spf-spawn-children` (FanOut, type 21), `spf-start-child`
  (SubProcess, type 14), `spf-boom` (script, type 7).

Child keys are `spf-{parentId:N}-{itemId}`, so a test finds every child from the parent id alone.

## Dependencies

Core only; no MockLab, no partner domain. Needs a runtime with vnext#1259: an older runtime ignores
`wakeOnSubProcessEnd` (the flows still publish) and the gate tests time out.

## What to check besides the test summary

On the parent's schema (`spf_parent`, `spf_mixed_parent`), after a run:

- one `all-done` per completed parent (`InstanceTransitions`), never two;
- no `InstancesCorrelations` row with `SubFlowType='P' AND "IsCompleted" AND "SettledAt" IS NULL` once the
  parents came to rest — an owed end left behind is a lost wake;
- no `Instances` row that is Active and carries `ParkedAt`;
- `spf_unwatched_parent`: every ended `P` row settled at close (the opt-out path is unchanged).

## Not covered here

- A cross-domain parent (the child in another domain): the end is handled in the parent's domain the same
  way, but running it needs the cross-domain lab.
- The spawn runs with `maxDegreeOfParallelism: 1`. Starting SubProcess children from one parent in parallel
  failed 7 of 8 items on 2026-11-30 (`Operations that change non-concurrent collections must have exclusive
  access`, master `2f53f944`) — a separate defect.
- The crash window (an owner crashes between its rest and its re-check after every delivery of a deferred end
  was spent) — a reconciler is a follow-up; not reproducible from a test.

## Run record

| Date | Runtime | Result |
|---|---|---|
| 2026-11-30 | master `2f53f944` (local core) | **red** — the gate tests time out in `spf-waiting` after every child ended (60 s); the spawn-race test's start answered 500 (the parallel-spawn defect above, before the spawn was made sequential); the 409 pin and the idle parent are green. |
| 2026-11-30 | vnext `1259-…` uncommitted, before the policy fix (local core) | **3/8** — every wake was refused with `Transition:100020 Transition '' is not available in current state 'spf-waiting'` (orchestration log): the wake's evaluation runs under an empty key and went through the state-machine rules. The ends stayed owed (`SettledAt` null), the parents parked with the marker. Fixed in the runtime (`ResumeModeSpecification`). |
| 2026-11-30 | vnext `1259-…` uncommitted, final tree on base `2f53f944` (local core) | **8/8 on three consecutive runs** (10–11 s each). Postgres, rows created after the redeploy: `spf_parent` 12 C + 3 B (the 409-pin parents, one child never ended), one `all-done` per completed parent, 0 with two; `spf_mixed_parent` 3 C; 0 ended `P` rows left unsettled; 0 Active or terminal rows with `ParkedAt`; `spf_unwatched_parent` 3 parked Busy in `spf-waiting`, every ended `P` row settled at close; `spf_idle_parent` 3 Active in `spf-idle`. Parents left parked by the broken build opened when their ends were redelivered (19 of them reached `spf-collected`). Full suite on the same build: 827 passed / 1 failed / 132 skipped — the red is `InstanceIdFilterLab.Task_SetFilterIdNotAGuid_FailsAsClientError`, the known local-database artefact (an `idf-reader` change without a version bump), red on master builds before. Not confirmed against traces: the OpenObserve and Postgres MCP servers were down; checked with `psql` and the host logs. |
