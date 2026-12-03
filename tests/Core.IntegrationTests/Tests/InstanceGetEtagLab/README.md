# InstanceGetEtagLab — instance GET 304, pinned reads and the data head on the instance row (Phase 5A)

Pins the read side of vnext single-commit hop Phase 5A (`claude/single-commit-hop-phase5a-d5cb28`, `af795690`):

- `InstancesData.VersionNo` is now `Sequence`: per instance, monotonic, `1..n` with no gaps. `data/history`
  items serve `sequence`, and no longer `versionNo`.
- `Instances` carries the data head: `DataMajor` / `DataMinor` / `DataPatch` / `DataSequence`. It is written
  in the same statement as the data row.
- The single-instance GET answers a matching `If-None-Match` with **304** from a one-row projection of the
  instance row. Row security is evaluated **before** the 304.
- `?version=` on the instance GET and the data function is resolved in SQL. The instance is loaded latest-only,
  then one data row is read.

Runtime handoff: `docs/integration/vnext-example/instance-data-head-on-instance-row.md` on that branch.

## Flows

`core/Workflows/instance-get-etag-lab/` (generator `build-instance-get-etag-lab.py`, 1.0.0), task
`core/Tasks/instance-get-etag-lab/ige-stamp.json`, extension
`core/Extensions/instance-get-etag-lab/ige-stamp-extension.json`, MockLab collection
`etc/docker/config/seed/instance-get-etag-collection.json`.

```
ige-plain:    start -> g-a --patch-step (Patch)--> g-b --minor-step (Minor)--> g-c --finish--> g-done
              updateData touch -> $self              data versions: 1.0.0 -> 1.0.1 -> 1.1.0
ige-secured:  start -> s-a       rowSecurity: role ige-reader sees instances whose owner == header x-ige-owner
ige-extended: start -> x-a       GetInstance extension ige-stamp-extension -> MockLab GET api/instance-get-etag/stamp
                                 (answers {"data":{"stamp":"<new guid>"}} on every call)
```

The extension is `type: 3` (DefinedFlows) with `scope: 1` (GetInstance), referenced only from `ige-extended`. The
handoff's example is a `Global` extension. A Global one would run on every flow's GET in the domain, including
every other suite and the DbCostLab read rows. The 304 path ignores extensions the same way for both types.

## Tests (`InstanceGetEtagLabTests`)

| Test | Steps | Pass |
|---|---|---|
| `A_ConditionalGet_Is304WithTheHeldETag_And200WithANewETagAfterATransitionAndAfterAnUpdateData` | start `ige-plain` → GET (G0) → conditional GET → `patch-step` → conditional GET with G0 → `touch {touched:1}` → conditional GET with G1 | 304 with G0; 200 + new ETag G1 after the transition; 304 with G1; 200 + new ETag G2 after the updateData; 304 with G2 |
| `B_ACallerTheRowRuleExcludes_HoldingAValidETag_Gets404_Never304` | start `ige-secured` as owner → owner GET (ETag) → owner conditional GET → same role, other owner, with the owner's ETag → no rule role, with the owner's ETag | owner: 200, then 304; both excluded callers: **404** |
| `C_VersionQuery_ReturnsTheRightBody_ForAFullAPartialAndAnOlderVersion` | start → `patch-step {p:1}` → `minor-step {m:1}`; GET `?version=` and `functions/data?version=` for `1.0.0`, `1.0.1`, `1.0`, `1.1.0`, `1.1` | history `1.1.0/1.0.1/1.0.0` with `sequence` 3/2/1 and no `versionNo`; each pinned body equals that version's data (`1.0` → 1.0.1's, `1.1` → 1.1.0's) on both endpoints |
| `D_AnUpdateDataWhoseMergeChangesNothing_WritesNoDataRow_AndKeepsTheETag` | start → `touch {touched:1}` → GET (ETag) → `touch {touched:1}` again | same number of data rows; conditional GET still 304 |
| `E_KnownStalenessPendingDecision_ExtensionAnswerChangesWithNoInstanceWrite_ConditionalGetStillAnswers304` | start `ige-extended` → two GETs → conditional GET with their ETag | the two GETs show different `extensions.igeStampExtension.stamp` under the **same** ETag; the conditional GET answers **304** |

**E pins a behaviour that is accepted but awaits the user's decision; it is not a guarantee.** The 304 is
decided from the instance row alone, and an extension's output is not part of the ETag. A client holding the
ETag therefore keeps a stale extension output until the instance itself is written. If the user rejects this,
the runtime will change and E is expected to fail. That is the point of pinning it: the change becomes a
decision, not an accident.

## Dependencies

- `core` runtime on `VNEXT_BASE_URL`, Phase 5A (`af795690`) or later.
- MockLab for E only. The test imports the collection through `_admin/collections/import` when the route is
  missing, and **skips** when MockLab is down. A–D need no MockLab.
- B uses the default caller-role provider (the `role` header).

## How to run

```bash
VNEXT_BASE_URL=http://localhost:4201 dotnet test tests/Core.IntegrationTests --filter "FullyQualifiedName~InstanceGetEtagLab"
```

## Runs

### 2026-12-03 — vnext Phase 5A `af795690` (DB `vNext_dbcost13`, system package published)

**5/5 passed**: A 120 ms, B 34 ms, C 62 ms, D 33 ms, E 183 ms. An earlier scripted probe on the same runtime
showed the same results, plus two things the tests do not assert:
- **The ETag is unchanged by the extension.** Two unconditional GETs of `ige-extended` returned the same ETag
  with two different stamps.
- **`?version=` with no match is not a 404.** `?version=9.9.9` on the instance GET answers **200** with no
  `attributes` key, and `functions/data?version=9.9.9` answers 200 with no `data` key. The handoff calls this
  "not found as before"; it is not asserted here.
