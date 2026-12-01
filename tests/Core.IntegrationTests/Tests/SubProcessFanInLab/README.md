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

### Corner cases (`SubProcessFanInLabTests.CornerCases.cs`)

| Test | Asserts |
|---|---|
| `ChildrenEndedSynchronously_OpenTheGate` | Children ended with `?sync=true`: the immediate relay closes each end and wakes the parent inline (vnext#1259 amendment A-3), the Inbox backup's delivery finds it covered; the gate opens once. |
| `ChildrenThatEndInsideTheirOwnStart_StillOpenTheGate` | `spf-instant-child` started synchronously ends inside its own start, before the parent wrote the correlation: the end is retried (log 10287) instead of acknowledged, the correlation closes, the gate opens once. |
| `ABusySubtypeGate_OpensWhenTheLastChildEnds` | `spf-busy-parent`: the gate is a Busy-subtype state; the parent rests Busy by its subtype and the last end opens it. |
| `AGateThatOpensBeforeItsTimer_IsNeverTimedOut` | `spf-timed-parent` (manual `abort` + 8 s `give-up` timer): both ends open the gate first; 10 s later still `spf-collected`, no `give-up`. |
| `AGateWhoseTimerFiresFirst_IsLeft_AndLaterEndsChangeNothing` | A 3 s timer moves the parent to `spf-timed-out`; the children's later ends change nothing. |
| `ChildrenEndingWhileTheParentRestsElsewhere_OpenTheGateWhenItArrives` | `spf-detour-parent` waits in an S SubFlow (`spf-holder`) while all children end; released through the parent, it enters the gate and opens it at entry. |
| `AnEndOfAFlowTheGateDoesNotList_WakesNothing_AndUpdateDataOpensTheGate` | `spf-all-children-parent` counts every child but is woken only by `spf-child`/`spf-instant-child`: the last end is an `spf-other-child`, so the gate stays shut — until the documented workaround, an `updateData`, opens it. |
| `AGateRuleThatThrows_KeepsTheGateShut_AndNeverFaultsTheParent` | `spf-throwing-parent`: the rule throws on the wake's evaluation; it counts as "not satisfied" (log 10270), no fault, no incident, the parent can still be cancelled. |
| `AGateInsideASubFlowChild_Opens_AndResumesItsGrandparent` | `spf-grandparent` runs `spf-parent` as an S SubFlow; the last end opens that gate and the grandparent resumes to `spf-done`. |
| `CancellingTheParkedParent_CascadesToItsChildren_AndTheirEndsWakeNothing` | Cancelling the parked parent cascades to its SubProcess children (as before #1259); their ends reach an ended parent and change nothing. |
| `ACancelRacingTheLastEnd_LeavesEachParentInOneConsistentEnd` | 6 parents, cancel and the last end sent together: each parent ends once (collected or cancelled), never faulted, `all-done` at most once. |
| `UpdateDataRacingTheEnds_OpensTheGateExactlyOnce` | 6 ends and 6 `updateData` on the parent at once: exactly one `all-done`. |
| `ManyParentsWithManyChildren_EachOpenExactlyOnce` | 6 parents × 8 children ended concurrently: every gate opens exactly once. |
| `APublishWithAMalformedWakeDeclaration_IsRefused` (×3) | Publish answers 400 naming `wakeOnSubProcessEnd` for a gate with no automatic transition, a blank key, a repeated key. |

### Cross-domain (`SubProcessFanInCrossDomainTests`, cross-domain lab only — skipped otherwise)

| Test | Asserts |
|---|---|
| `ACoreParent_TheLastPartnerChildToEnd_OpensTheGate` | `spf-xd-parent` (core) starts `spf-xd-child` in partner; the last partner end opens the core gate once. |
| `ACoreParent_PartnerChildrenEndingConcurrently_OpenTheGateOnce` | 8 partner children ended concurrently: one `all-done`. |
| `ACoreParent_PartnerChildrenEndedSynchronously_OpenTheGate` | Sync partner ends: the relay is the only delivery across the boundary (the partner Inbox drops an end whose parent is in core), so it must wake the parent inline. Red before A-3 (3 owed ends, 2/2 runs). |
| `ACoreParent_ACancelledPartnerChild_CountsAsEnded` | A cancelled partner child counts as ended. |
| `APartnerParent_TheLastCoreChildToEnd_OpensTheGate` | `spf-xd-partner-parent` (partner) starts `spf-child` in core; the last core end opens the partner gate once. |
| `APartnerParent_CoreChildrenEndedSynchronously_OpenTheGate` | The same, the core children ended with `?sync=true`. |

## Flows

- `core/Workflows/subprocess-fan-in-lab/` (version `1.0.5`) — children `spf-child`, `spf-other-child`,
  `spf-instant-child`, `spf-holder`; parents `spf-parent`, `spf-mixed-parent`, `spf-unwatched-parent`, `spf-idle-parent`,
  `spf-busy-parent`, `spf-timed-parent`, `spf-detour-parent`, `spf-throwing-parent`, `spf-all-children-parent`,
  `spf-grandparent`, `spf-xd-parent`. Regenerate with `build-subprocess-fan-in-lab.py` after editing `src/*.csx` (bump
  `VERSION` and `SpfSpawnChildMapping.csx` `LabVersion`, and for the partner side `PARTNER_VERSION` and
  `SpfSpawnXdChildMapping.csx` `PartnerVersion`: publish is version-immutable).
- `core/Tasks/subprocess-fan-in-lab/` — `spf-spawn-children` / `spf-spawn-xd-children` (FanOut, type 21),
  `spf-start-child` / `spf-start-xd-child` (SubProcess, type 14), `spf-boom` (script, type 7).
- `partner/Workflows/subprocess-fan-in-xd/`, `partner/Tasks/subprocess-fan-in-xd/` (version `1.0.2`) — `spf-xd-child`,
  `spf-xd-instant-child`, `spf-xd-partner-parent` and its tasks (written by the same generator, published by the
  CrossDomainLab fixture). `spf-xd-instant-child` serves the cross-domain early-end case, which is open on this
  runtime (see Not covered here).

Child keys are `spf-{parentId:N}-{itemId}`, so a test finds every child from the parent id alone.

## Dependencies

Core only for `SubProcessFanInLabTests` (no MockLab). `SubProcessFanInCrossDomainTests` need the cross-domain lab
(`labs/cross-domain/lab.sh up`) and skip without it. Needs a runtime with vnext#1259: an older runtime ignores
`wakeOnSubProcessEnd` and lacks `context.Related.SubCorrelationsAsync`, so the gate rules cannot compile there and the
gate tests time out.

**Trap:** a runtime of another release sharing the same Redis rewrites the cached definitions. Before vnext#1259 bumped
the component cache shape to `s4`, an older runtime stripped `wakeOnSubProcessEnd` from them and the gates stopped
opening for the newer runtime too (measured 2026-12-01). With `s4` the two releases use disjoint keys.

## What to check besides the test summary

On the parent's schema (`spf_parent`, `spf_mixed_parent`), after a run:

- one `all-done` per completed parent (`InstanceTransitions`), never two;
- no `InstancesCorrelations` row with `SubFlowType='P' AND "IsCompleted" AND "SettledAt" IS NULL` once the
  parents came to rest — an owed end left behind is a lost wake;
- no `Instances` row that is Active and carries `ParkedAt`;
- `spf_unwatched_parent`: every ended `P` row settled at close (the opt-out path is unchanged).

## Not covered here

- The spawn runs with `maxDegreeOfParallelism: 1`. Starting SubProcess children from one parent in parallel
  failed 7 of 8 items on 2026-11-30 (`Operations that change non-concurrent collections must have exclusive
  access`, master `2f53f944`) — a separate defect.
- The crash window (an owner crashes between its rest and its re-check after every delivery of a deferred end
  was spent) — a reconciler is a follow-up; not reproducible from a test.
- **Known issue on this runtime** (`subprocess-wake-cross-domain-early-end`, vnext-meta): a partner child started
  synchronously that ends inside its own start relays its end before the core parent's SubProcess task wrote the
  correlation; core refuses it for a retry, and across the boundary nothing retries it (the partner Inbox drops an end
  whose parent is in core) — the gate never opens, only cancel ends the parent. Within one domain the same end is retried
  through the Inbox (`ChildrenThatEndInsideTheirOwnStart_StillOpenTheGate`). The fix — the SubProcess task records the
  child before it starts it — and its cross-domain tests are on the follow-up branches (vnext
  `1259-2-fix-cross-domain-parent-child-issue`, vnext-example `test/subprocess-fan-in-1259-2`).

## Run record

| Date | Runtime | Result |
|---|---|---|
| 2026-11-30 | master `2f53f944` (local core) | **red** — the gate tests time out in `spf-waiting` after every child ended (60 s); the spawn-race test's start answered 500 (the parallel-spawn defect above, before the spawn was made sequential); the 409 pin and the idle parent are green. |
| 2026-11-30 | vnext `1259-…` uncommitted, before the policy fix (local core) | **3/8** — every wake was refused with `Transition:100020 Transition '' is not available in current state 'spf-waiting'` (orchestration log): the wake's evaluation runs under an empty key and went through the state-machine rules. The ends stayed owed (`SettledAt` null), the parents parked with the marker. Fixed in the runtime (`ResumeModeSpecification`). |
| 2026-11-30 | vnext `1259-…` uncommitted, final tree on base `2f53f944` (local core) | **8/8 on three consecutive runs** (10–11 s each). Postgres, rows created after the redeploy: `spf_parent` 12 C + 3 B (the 409-pin parents, one child never ended), one `all-done` per completed parent, 0 with two; `spf_mixed_parent` 3 C; 0 ended `P` rows left unsettled; 0 Active or terminal rows with `ParkedAt`; `spf_unwatched_parent` 3 parked Busy in `spf-waiting`, every ended `P` row settled at close; `spf_idle_parent` 3 Active in `spf-idle`. Parents left parked by the broken build opened when their ends were redelivered (19 of them reached `spf-collected`). Full suite on the same build: 827 passed / 1 failed / 132 skipped — the red is `InstanceIdFilterLab.Task_SetFilterIdNotAGuid_FailsAsClientError`, the known local-database artefact (an `idf-reader` change without a version bump), red on master builds before. Not confirmed against traces: the OpenObserve and Postgres MCP servers were down; checked with `psql` and the host logs. |
| 2026-12-01 | vnext `d86f4c78` + cache shape `s4` (uncommitted), flows 1.0.3 | Single domain **24/24 on three consecutive runs**; full suite 844/3/138 (InstanceIdFilter artefact, the SubflowCostLab test that needs master `98a6f9da`, one test race fixed since). Cross-domain 4/5 on two runs: `ACoreParent_PartnerChildrenEndedSynchronously_OpenTheGate` red — a sync end left the wake to an Inbox backup that does not exist across domains (3 owed ends; `updateData` opened the gate). Same-domain: with the Inbox worker down, the backups of sync ends were lost too. |
| 2026-12-01 | + vnext#1259 amendment A-3 (a sync relay wakes the parent inline, uncommitted), flows core 1.0.5 / partner 1.0.2 | Single domain **24/24 on three consecutive runs**; psql: one `all-done` per completed parent, 0 owed ends, 0 Active/terminal rows with `ParkedAt`. Inbox worker killed: sync ends opened the gate before the last caller was answered (19–30 ms per call), cancel+finish mix too; async ends as before. Full suite 845/2/140 (the two known reds above). Cross-domain **6/7 on two runs**: both sync-end cases green; `ACoreParent_PartnerChildrenThatEndInsideTheirOwnStart_OpenTheGate` red (see Not covered here). CrossDomainLab regression 47/5/2 — the same reds as before the change (FileOffload: the partner sidecar has no `vnext-blob-local`; BusyRestNotification needs master `6a5316f1`). Host logs: 0 wake failures (10288/10289). |
| 2026-12-02 | vnext PR #1384 head `10c98715` (#1259 merged with master, DeepSource fixes), flows core 1.0.5 / partner 1.0.2 | Single domain **24/24 on three consecutive runs** (local core); psql over 363 `P` records: none left open after its child ended, every one pinned to its child's version; one `all-done` per completed parent, 0 owed ends, 0 Active/terminal rows with `ParkedAt`; host logs: 9 × 10287 (the instant children's ends retried through the Inbox until their correlation existed, as designed on this runtime), 0 wake failures. Full suite 846/1/139 (the InstanceIdFilter artefact). Cross-domain **6/6 on two runs**; CrossDomainLab regression 48/4/2 (FileOffload: the partner sidecar has no `vnext-blob-local` — environment). Not confirmed against traces: the OpenObserve and Postgres MCP servers were not reachable; checked with `psql` and the host/container logs. |
