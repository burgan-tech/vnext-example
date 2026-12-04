# SubProcessHopLab — SubProcess correlation in the single-commit hop (Phase 4, Phase 5B)

Pins two Phase 4 rules of the vnext single-commit hop (`claude/single-commit-hop-phase4-0ee862`, `46b2e3fe`) and
the Phase 5B change to S1 (`claude/single-commit-hop-phase5b-85cff3`, `3aa98f34`):

- The SubProcess `P` correlation is written by the hop's **flush**, not by a mid-hop save. A discarded hop
  therefore leaves no correlation.
- A child's terminal event that reaches the parent's domain **before** that flush finds no correlation yet. The
  runtime parks it as pending (a short-TTL record in Redis, log 40142 `SubItemCorrelationPending`, the inbox
  message is retried). A redelivery after the flush closes the correlation. Once the record has expired the event
  is dropped (`SubFlowCorrelationNotFound`) and the inbox message ends Processed.
- **Phase 5B:** a same-process child that ends **inside its own start**, while the parent's hop that started it is
  still running, no longer takes that path. Its terminal is stored on the running hop's record of the child, and
  the parent's commit writes the correlation **already closed** with the child's outcome (log 40144 `SubProcess
  correlation … closed in the running hop`; `SubFlow.Completion` tagged `vnext.subflow.result =
  stored_in_running_hop`). No 40142, no redelivery. The Inbox backup of the same terminal later finds the
  correlation settled (`correlation_already_settled_prelock`). A child that ends after its start returned, or a
  cross-domain child, still takes the 40142 path; so does S4's child, whose hop is discarded.

Spec: `phase4-handover.md` § "Integration scenarios for vnext-example", and for S1 since 5B the handoff
`single-commit-hop-fewer-reads.md`. This suite builds **S1** and **S4**.
S2 (a faulted hop leaves no job row / timer) cannot be reached from a flow definition and is unit-tested in the
runtime. S3 (cross-domain) waits for a decision.

## Flows

`core/Workflows/subprocess-hop-lab/` (generator `build-subprocess-hop-lab.py`, 1.0.0), tasks
`core/Tasks/subprocess-hop-lab/` (`sp-subprocess` type 14, `sp-fail` type 7). No MockLab.

```
sp-early-parent (S1): start -> sp-a --go (SubProcess sync -> sp-early-child)--> sp-b --finish--> sp-done
sp-early-child:       start -> c-init --auto--> c-done        (finishes inside its own start)
sp-discard (S4):      start -> sd-a --go (1: SubProcess sync -> sp-discard-child, 2: sp-fail, no boundary)--> sd-b
sp-discard-child:     same shape as sp-early-child
```

The SubProcess mappings hand the child `parentId`. S1's mapping also writes `childId` into the parent's data.
S4's hop is discarded, so that output would never land; the test finds S4's children by filtering
`sp-discard-child` instances on `parentId`. `sp-fail` always throws from its `OutputHandler`, and the
transition carries no error boundary.

## Tests (`SubProcessHopLabTests`)

| Test | Steps | Pass |
|---|---|---|
| `S1_ChildFinishesInsideTheParentsHop_ThePCorrelationIsWrittenClosedByTheParentsCommit` | start → `PATCH go?sync=true` → **one** read of the parent's correlations, no poll → parent and child state → OpenObserve (traces + logs for the child id, bounded wait 45 s) | API: exactly one correlation, `subFlowType: P`, `subFlowInstanceId` = the child, already `isCompleted: true` with `terminalOutcome: completed`; parent Active at `sp-b`, child `C` at `c-done`. OpenObserve: exactly one `SubFlow.Completion` with `vnext_subflow_result = stored_in_running_hop`, one with `correlation_already_settled_prelock` (the Inbox backup), exactly one 40144 line (`closed in the running hop`), **no** 40142 line (`is not committed yet`) |
| `S4_ADiscardedHop_LeavesNoSubProcessCorrelation_AndRetryStartsASecondChild` | start → `PATCH go?sync=true` → wait `F` → watch the parent for **75 s** → `POST retry?sync=true` → wait `F` again | `F` at `sd-a`, one incident (`go` / `sp-fail`), no correlation (`correlations` and `activeCorrelations` empty), one child `C` at `c-done`. The parent stays `F` at `sd-a` with no correlation through the whole 75 s. After the retry: a second child `C`, a second incident (`sp-fail`), still `F` at `sd-a` with no correlation |

S1 fails with `OPEN CORRELATION AFTER THE HOP: parent …/{id}, child …/{id}`, or with `THE CHILD'S TERMINAL TOOK
THE 40142 PATH` / a missing span or line, listing what OpenObserve returned. S4 fails with
`DISCARDED HOP LEFT A CORRELATION: sp-discard/{id}`, or names the state the parent moved to.

**S4 is slow (`[Trait("Speed", "slow")]`); S1 is not** since 5B: it reads the correlation once and waits only
for OpenObserve to receive the spans and lines (a few seconds).
- **S1** used to poll up to 200 s for an Inbox redelivery (≈60 s, ≈180 s with the default delay). That budget is
  gone: on 5B a correlation still open after the request returned is a failure.
- **S4** takes about 80 s: the 75 s hold plus the two hops. `SP_HOP_HOLD_SECONDS` overrides the hold; 0 skips it.
- To leave both out: `--filter "Speed!=slow"`.

Every wait polls (1 s, or the base class's 250 ms); nothing sleeps blindly.

### Asserted through the API, and what is not

| What | Where |
|---|---|
| The parent's correlations, open and closed, with type, child id, `isCompleted`, `terminalOutcome` | state function `GET …/functions/state` → `correlations` (full set) and `activeCorrelations` |
| Parent and child state / status | `functions/state` |
| S4's children | `GET sp-discard-child/instances?filter={"attributes":{"parentId":{"eq":…}}}` |
| Incidents, retry | `GET …/incidents`, `POST …/retry` |
| S1: which path the child's terminal took (40144 + `stored_in_running_hop`, or 40142) and the Inbox backup's `correlation_already_settled_prelock` | **not in the API**: S1 reads them from OpenObserve (`OpenObserveProbe`, stream `vnext`: trace column `vnext_subflow_result` by `vnext_subflow_instance_id`; log `body` by `subinstanceid`). OpenObserve unreachable, or nothing for the child within 45 s → S1 **skips** after its API part passed. Variables as DbCostLab (`OPENOBSERVE_URL`, `_ORG`, `_STREAM`, `_USER`, `_PASSWORD`) |
| The pending record (`vnext:sub-pending:*` in Redis) and its TTL | **not in the API**: Redis |
| S4's redeliveries (40142), then the drop after the TTL (`SubFlowCorrelationNotFound`), and the inbox message ending Processed rather than DeadLetter | **not in the API**: host log and `sys_queues` |

On Phase 4 S1 passed either way (early event redelivered, or arriving after the flush); only the host log said
which. Since 5B S1 pins the running-hop path, so a Phase 4 / 5A runtime fails it on the 40142 line, even when the
correlation was already closed on the first read (the Phase 4 run below closed it within the same second).

### Not asserted: TTL expiry in S4

The child's terminal event is retried by the inbox at about 0, 60, 180, 420 and 900 s; a fifth failure
dead-letters. The pending record lives `SubProcess:PendingCorrelationTtlSeconds`: **120 s** on `46b2e3fe`, and
**210 s** from vnext `a8833255` on.
- With 120 s, the attempts at about 0 and 60 s find the record and are redelivered (40142). The attempt at about
  180 s finds it gone, logs `Correlation not found for SubFlow instance …` (`SubFlowCorrelationNotFound`) and
  the event is dropped.
- With 210 s, the attempt at about 180 s is redelivered too, and the drop moves to the attempt at about 420 s.

The test does not wait for the drop: it takes 3–7 minutes, and the default is changing. Check it in the host log
for the instance ids in § Runs. The test does cover the first redelivery: the parent is held for 75 s and must
not move or gain a correlation.

### Before Phase 4 (master / Phase 3)

- **S1:** the child's terminal relay ran inside its start, before the parent's correlation row existed. The log
  shows `SubFlowCorrelationNotFound` and the correlation stayed open forever, so S1 fails with
  `OPEN CORRELATION`.
- **S4:** the correlation was saved mid-hop, so the faulted parent kept a `P` row (closed later by the child's
  completion), and a retry added a second one. S4 fails with `DISCARDED HOP LEFT A CORRELATION`.

## Dependencies

- `core` runtime on `VNEXT_BASE_URL`: S1 needs Phase 5B (`3aa98f34`) or later, S4 Phase 4 or later. Same domain
  only; no MockLab.
- S1 needs OpenObserve receiving the runtime's traces and logs (vnext docker infra, `localhost:5080`); without it
  S1 skips after the API part. S4 needs no OpenObserve.
- The inbox retry delay is not shortened. Shortening it (`Aether__Inbox__RetryBaseDelay`) does not change S1 on 5B.

## How to run

```bash
VNEXT_BASE_URL=http://localhost:4201 dotnet test tests/Core.IntegrationTests --filter "FullyQualifiedName~SubProcessHopLab"
```

## Runs

### vnext Phase 5B `3aa98f34`: S1 tightened (not run here)

The coordinator's 5B run passed the old S1 unchanged. Its OpenObserve data, read before S1 was rewritten, shows
the path the new S1 pins. Parent `sp-early-parent` `ca857176-fe21-4d5e-8ed6-e99168e5ebd9`, child
`a98f4bd9-fefe-46b9-8a50-38659abfbdc3`:
- One 40144 line in the `go` request, no 40142 line for the child.
- `SubFlow.Completion` with `stored_in_running_hop` in the `go` trace, then 13 ms later
  `correlation_already_settled_prelock` in the `InstanceSubCompleted.Handle` trace (the Inbox backup).

The new S1's SQL returns exactly that for this child. For an S1 child of an earlier run on a pre-5B runtime the
same day (`137c02d4-d630-4395-beaa-4d5efe4763c4`) it finds two 40142 lines and no running-hop span, so S1 would
fail there. S4 is unchanged: its child still logs 40144 in the discarded hop, then 40142 and
redeliveries, because the discarded hop never writes the correlation.

### 2026-12-03 — vnext Phase 4 `46b2e3fe` (DB `vNext_dbcost10`, default inbox retry delay)

Locally built runtime on `http://localhost:4201`. **2/2 passed.** The log lines are from OpenObserve
(stream `vnext`, logs), searched by child id.

| Test | Result | Duration | Parent | Child(ren) |
|---|---|--:|---|---|
| S1 | passed | 207 ms | `sp-early-parent` `115e93fc-f9ac-479e-a9a3-83cdfa4d5b5c` | `sp-early-child` `fbc65a51-c167-45fb-ab57-efcaddff5fb0` |
| S4 | passed | 1 m 15 s | `sp-discard` `38c3217d-b12a-4f03-b8e7-9d6723fce2b0` | `sp-discard-child` `6347d886-5489-4910-9bfe-cda667a302a7` (first hop), `e05cf58b-8d5a-4b5b-9f83-ec2ab9549a6d` (retry) |

The whole run took 5.7 min. Most of that is the fixture's domain publish (498 files, 492 answered
409 "already stored"), not the tests.

- **S1 took the early path, and the correlation closed in the same second.** The child completed inside its
  start (11:55:10). The parent's domain logged `Correlation for sub item … is not committed yet; completed
  delivery will be retried` (40142). Within the same second it logged `SubFlow correlation completed`. So the
  first read after `go` already saw `isCompleted: true, terminalOutcome: completed`. This run did not need
  the ≈60 s inbox redelivery; the 200 s budget covers the case where it does.
- **S4, first child `6347d886`:**
  - 11:55:10: 40142 twice, then `Transient 503 forwarding POST …/sp-discard/instances/{parent}/complete …;
    will re-deliver`.
  - 11:56:12 (≈62 s later): redelivered, 40142 again.
  - The parent stayed `F` at `sd-a` with no correlation for the whole 75 s hold.
- **S4, retry:** started the second child `e05cf58b` (11:56:26, 40142 at once) and faulted again on
  `sp-fail`. Two incidents in total; still no correlation.
- **S4 drop, checked after the run (not by the test):**
  - 11:58:13 (≈183 s after the child started): the first child's next attempt logged `Correlation not found for
    SubFlow instance 6347d886-…`.
  - No delivery for it appeared after that (log checked to 12:02:50, past the ≈420 s attempt), consistent with the
    inbox message ending Processed. `sys_queues` was not read.
  - This is the 120 s TTL of `46b2e3fe` (`SubProcessOptions.PendingCorrelationTtlSeconds = 120`); with
    `a8833255`'s 210 s this attempt would be redelivered instead.
