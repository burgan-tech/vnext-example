# GateRaceLab — stranded parked-gate race

Pins the race behind vnext PR #1395 (fix `32c67b43` on the single-commit hop Phase 2 branch): an instance
parked Busy on an automatic gate must not be stranded when the data that opens the gate is committed by
a concurrent `updateData` while the chain is between "load" and "rest at the gate".

## The rule under test

State `b`'s only exit is the automatic `go` (rule `flag == true`). While the rule is false the instance
rests **Busy** at `b` (parked gate); by design the next `updateData`'s continuation moves it. Whoever
commits LAST — the chain that parks at `b`, or the `updateData` that writes `flag` — must re-evaluate
the gate. Before the fix neither side did: the instance stayed Busy at `b` with `flag: true` in its data
and nothing left to move it (the ContractSigning `awaiting-renders` incident, 2026-12-03).

## Flows

`core/Workflows/gate-race-lab/` (generator `build-gate-race-lab.py`, 1.0.0), tasks
`core/Tasks/gate-race-lab/`, MockLab collection `etc/docker/config/seed/gate-race-collection.json`.

```
start -> a --to-b (automatic, onExecute: slow MockLab GET)--> b --go (automatic, flag == true)--> done
updateData set-flag -> $self
```

| Flow | `to-b` task | `set-flag` | Side | Fix |
|---|---|---|---|---|
| `gate-race-data` | `gate-race-slow-800` → `GET api/gate-race/delay-800/slow` (800 ms, `{slow: true}`) | no task; body `{flag: true}` | data: the flag commits while the hop is in flight, the chain's gate runs on its in-memory data | D (parking owner re-checks) |
| `gate-race-state` | `gate-race-slow-300` → `GET api/gate-race/delay-300/slow` (300 ms) | task `gate-race-flag-800` → `GET api/gate-race/flag-800/flag` (800 ms, `{flag: true}`) | state: the updateData loaded `a`, writes the flag after the chain committed `b`, evaluates `a`'s autos | A (updateData re-checks the persisted state) |

The spec named one flow `gate-race` with two `updateData` variants; a flow has one `updateData`, so the two
variants are two flows.

## Tests (`GateRaceLabTests`)

| Test | Steps | Pass |
|---|---|---|
| `DataSide_UpdateDataCommitsWhileTheGateHopIsInFlight_TheGateStillOpens` | start `sync=false` (the chain runs in a job = live owner) → wait Busy at `a` → +200 ms → `PATCH set-flag {flag:true}?sync=true` | `C` at `done`, `flag: true`, exactly one `go` and one `to-b` record |
| `StateSide_UpdateDataLoadedTheOldState_TheGateOfTheNewStateStillOpens` | start `sync=false` → wait Busy at `a` (20 ms poll) → +50 ms → `PATCH set-flag?sync=true` (its own 800 ms task) | same |

Each test is a theory over `GATE_RACE_RUNS` runs (default **10**). A run polls the persisted state for
`C` up to 8 s; otherwise it fails with `STRANDED {flow}/{id}`, the state and status, whether `flag` is in
the data, and the number of transitions / active correlations on the state function (0 / 0 = nothing
left that could move it).

**Timing.** The order is forced by the MockLab delays. One offset is deliberate: `set-flag` is sent
200 / 50 ms after the instance is observed Busy at `a` (polled every 20 ms), because "the hop's task is in flight" has no
observable signal — MockLab logs a request only after it answered (measured: an 800 ms call appears in
`_admin/logs` at ~890 ms). Every run then checks the order after the fact: MockLab answered the `to-b`
call for this instance (identified by the `baggage: workflow.instance.id` header) **after** `set-flag`
was sent. A run that missed the window fails `INCONCLUSIVE`, never passes.

"No job active" is not directly readable over the API (no read surface for `BackgroundJobs`); the
stranded message reports the state function's transitions and correlations instead, and the host log /
`sys_queues."BackgroundJobs"` is the direct check.

## Dependencies

- `core` runtime on `VNEXT_BASE_URL`.
- MockLab (`docker compose up -d`). A running MockLab never re-imports a collection, so the test imports
  `gate-race-collection.json` through `POST _admin/collections/import` when its routes are missing.
  MockLab down → **skip**.

## How to run

```bash
VNEXT_BASE_URL=http://localhost:4201 dotnet test tests/Core.IntegrationTests --filter "FullyQualifiedName~GateRaceLab"
```

## Expected results

The `master` and "with the fix" rows are the spec's expectation (`phase2-stranded-busy-race.md`), not runs
made here; the "before the fix" row was run (§ Runs).

| Runtime | Data side | State side |
|---|---|---|
| vnext `master` (`b1a03a70`) | `done` (each task output append refreshed `LatestData` from the head) | stranded Busy at `b` (same state-side race; window step 50 → commit) |
| Phase 2/3 before the fix | stranded Busy at `b` | stranded Busy at `b` |
| with `32c67b43` | `done` (log 10286 `ParkedGateRecheckTookOver`, state b, go) | `done` (log 10182 then 10286) |

## Runs

### 2026-12-03 — before the fix: vnext Phase 3 build `31d48057` (no `32c67b43`)

Locally built runtime on `http://localhost:4201` (DB `vNext_dbcost7`), MockLab with the gate-race collection
imported live. **Both tests reproduce the race: 10/10 runs stranded each.** Every run passed the race-window
check first (MockLab answered `to-b` after `set-flag` was sent), then ended Busy at `b` with `flag: true` in
the data, 0 transitions and 0 active correlations on the state function.

| run | data side — stranded instance (`gate-race-data`) | state side — stranded instance (`gate-race-state`) |
|--:|---|---|
| 1 | `aafa0f8b-a355-486b-995f-f7389772bcef` | `8b23b890-05c7-457e-942c-e974dbb2d58e` |
| 2 | `7f195865-95af-4383-b1b7-153e5acf4ade` | `42c43154-d351-4053-942e-448e540745ee` |
| 3 | `9fe1e58e-d58a-40d6-a8d9-e8cba7c12ab6` | `f1417978-2573-41f0-80a1-d9adc3d69a89` |
| 4 | `77f30d64-0dd7-49c4-859e-df56d7a69e64` | `a80e2a2c-0061-4726-ac03-bb03853d6d83` |
| 5 | `41112114-9ab2-4f05-80d3-2675a03a61aa` | `ec54deba-877c-4086-aa22-b21b80221987` |
| 6 | `d42b9ba3-f90f-4e9c-b102-8a903987565d` | `346f5162-c137-4d2e-8bb5-49b0c74a57b2` |
| 7 | `bc58f7c2-efe9-4d77-a38a-f9fbdcffd4af` | `a5ecf578-e8e9-415a-81af-87ac71bc2fb2` |
| 8 | `00d78802-c2b6-425a-b3fb-fb1073f43bd7` | `aba9edb2-1cb5-421e-ba97-8575ae06fe38` |
| 9 | `8d905b04-5219-415b-8195-2e97b8b16979` | `8c3318bd-dfcb-4883-b90f-6f21df156fbe` |
| 10 | `12ab85f3-8220-47e2-ab13-f8aed05246b2` | `e030698f-eb7c-4453-a9d1-9ea0a1070247` |

First attempt of the state side: 10/10 **inconclusive**, not stranded — the base class's 250 ms poll plus a
100 ms offset sent `set-flag` 7–68 ms after `to-b`'s 300 ms task had answered, so the updateData loaded `b`.
The 20 ms poll and 50 ms offset above are what make the run race; no assertion was loosened.

### With the fix

Pending: the coordinator restarts the runtime on `32c67b43`.
