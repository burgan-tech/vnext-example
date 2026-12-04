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
- A GET that any extension applies to is **always 200, never 304**, even when its body has not changed. It takes
  the full path and runs the extension on every read (vnext `974ecc0b`; `829c93dc` still answered 304 on an
  unchanged body-hash ETag).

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
ige-extended: start -> x-a       (1.0.1) GetInstance extension ige-stamp-extension 1.0.1
                                 -> MockLab GET api/instance-get-etag/stamp?instance={id}
                                 (answers {"data":{"stamp":"seed-{id}"}} until a test moves it)
```

MockLab answers the same stamp for an instance until a test moves it. `IgeStampMock.SetStampAsync` adds a
`query.instance` rule to the mock through the admin API (`PUT _admin/mocks/{id}`), so the extension's answer
changes and nothing writes the instance. `ClearAsync` removes the rule. `ige-stamp-extension` and `ige-extended`
are 1.0.1: their 1.0.0 versions called the route without the instance id, and it answered a new guid on every
call. `IgeStampMock.EnsureSeededAsync` imports the collection when the route is missing. When an older import is
still live, it rewrites that import's answer to the committed one.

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
| `E_ExtensionRead_IsAlways200_FreshAnswerAndNewETagWhenTheAnswerMoves_StillFull200WhenItDoesNot` | start `ige-extended` → stamp `e-1` → GET (G1) → stamp `e-2` → GET with G1 → GET with G2 | GET: `e-1`. With G1: **200**, `e-2`, new ETag G2. With G2 while the stamp stays `e-2`: still **200**, with `attributes` and `e-2`. The data history row count is unchanged |

E proves that a GET an extension applies to is never a 304. A client holding an ETag gets the fresh extension
output as soon as it changes, even though the instance was not written. When nothing changed, it still gets
the full body. E fails on two earlier runtimes:
- On `af795690`, the conditional GET with G1 answered 304 from the instance row.
- On `829c93dc`, the GET with G2 answered 304 on the unchanged body hash.

## Dependencies

- `core` runtime on `VNEXT_BASE_URL`, Phase 5A `974ecc0b` or later. On `af795690` and `829c93dc`, A–D pass and E fails.
- MockLab for E only. E needs the admin API: `_admin/mocks`, `PUT _admin/mocks/{id}`, and
  `_admin/collections/import` when the route is missing. E **skips** when MockLab is down. A–D need no MockLab.
- B uses the default caller-role provider (the `role` header).

## How to run

```bash
VNEXT_BASE_URL=http://localhost:4201 dotnet test tests/Core.IntegrationTests --filter "FullyQualifiedName~InstanceGetEtagLab"
```

## Runs

### vnext Phase 5A `974ecc0b`: E expects 200 on every read (not run here)

E expects 200 with the fresh stamp and a new ETag, then 200 again with the current ETag. The earlier `829c93dc`
version of E expected a 304 for that second read. The coordinator runs the suite on `974ecc0b`.

### 2026-12-03 — vnext Phase 5A `af795690` (DB `vNext_dbcost13`, system package published)

This run used the earlier E, which pinned the 304. That test and its guid-per-call mock have since been replaced.

**5/5 passed**: A 120 ms, B 34 ms, C 62 ms, D 33 ms, E 183 ms. An earlier scripted probe on the same runtime
showed the same results, plus two things the tests do not assert:
- **The ETag is unchanged by the extension** (`af795690` only). Two unconditional GETs of `ige-extended` returned
  the same ETag with two different stamps.
- **`?version=` with no match is not a 404.** `?version=9.9.9` on the instance GET answers **200** with no
  `attributes` key, and `functions/data?version=9.9.9` answers 200 with no `data` key. The handoff calls this
  "not found as before"; it is not asserted here.
