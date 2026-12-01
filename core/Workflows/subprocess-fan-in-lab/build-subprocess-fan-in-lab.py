#!/usr/bin/env python3
"""Regenerates the subprocess-fan-in-lab workflow and task JSON files (vnext#1259).

A parent starts one SubProcess child per item (FanOut over `$.items`, inner SubProcess task, async), then
waits in a fan-in gate: a state whose automatic transition `all-done` opens when every child it started
has ended (`SpfAllSettledRule`, over the parent's correlations through `context.Related`).

* spf-child — rests Active in `spf-working` until the test ends it: `finish` (Completed), `boom` (a
  throwing task faults it) or the reserved `cancel` (Cancelled).
* spf-parent — the gate `spf-waiting` declares `wakeOnSubProcessEnd: ["spf-child"]` and has only the automatic
  `all-done`, so the parent rests Busy there with no owner. A `$self` shared transition `report` is available in the gate: the consumer's hand-built
  report path, which a Busy parent refuses with 409.
* spf-mixed-parent — the same gate plus a manual `abort`, so the parent rests Active there.
* spf-unwatched-parent — the same gate WITHOUT `wakeOnSubProcessEnd`: the wake is opt-in, so its gate stays shut.
* spf-idle-parent — moves on to `spf-idle`, which has only a manual `close`: a parent waiting on nothing.
* spf-busy-parent — the gate is a Busy-subtype state: the parent rests there Busy by its subtype.
* spf-timed-parent — the gate also has a manual `abort` (rests Active) and a timer `give-up` after
  `$.giveUpSeconds`.
* spf-detour-parent — after spawning it waits in an S SubFlow (`spf-holder`, ended by `release`) before it
  enters the gate: children end while the parent rests elsewhere.
* spf-throwing-parent — the gate's rule throws once any child has ended (a broken gate).
* spf-all-children-parent — the gate counts every child, of any flow, but is woken only by spf-child and
  spf-instant-child (never by spf-other-child).
* spf-grandparent — starts spf-parent as an S SubFlow: the gate lives in a SubFlow child.
* spf-other-child — an spf-child under another key, which no gate lists.
* spf-instant-child — runs straight to its end; started synchronously it ends inside its own start.
* spf-instant-boom-child — runs straight into a throwing task: it faults inside its own start.
* spf-parallel-parent — spf-all-children-parent's gate, spawned by a fan-out that starts 4 children at a time.
* spf-holder — the S SubFlow spf-detour-parent waits in.
* spf-missing-child is never published: an item naming it makes that child's start fail (vnext#1259: the SubProcess
  task records a child before it starts it, and withdraws the record when the start fails).

Cross-domain (the partner side is written under partner/, published by the CrossDomainLab fixture):
* spf-xd-parent (core) — starts `$.childFlow` (spf-xd-child by default) in partner, sync when `$.childSync`; the gate
  is woken by spf-xd-child and spf-xd-instant-child ends.
* spf-xd-child (partner) — rests in `spf-working` until `finish` or `cancel`.
* spf-xd-instant-child (partner) — runs straight to its end; started synchronously it ends inside its own start.
* spf-xd-instant-boom-child (partner) — faults inside its own start.
* spf-xd-slow-child (partner) — its start runs a task that waits 65 s before it ends: started synchronously by
  spf-xd-impatient-parent the start call outlasts the orchestration's 60 s remote-invocation timeout
  (`ExecutionApi:InvocationTimeoutSeconds`) and fails while the child lives on. (The SubProcess task's own `timeoutSeconds`
  bounds only the URL path; the Dapr path ignores it — measured 2026-12-01.)
* spf-xd-impatient-parent (core) — spf-xd-parent whose SubProcess child (spf-xd-slow-child) outlasts the start call.
* spf-xd-subflow-parent (core) — runs spf-xd-instant-boom-child in partner as an S SubFlow: the child faults inside
  its own start, so the parent must fault too (a fault that never crossed the boundary left it waiting forever).
* spf-xd-partner-parent (partner) — starts `$.childFlow` in core; the gate is woken by spf-child and spf-instant-child ends.

Every parent declares the reserved `cancel` (→ `spf-cancelled`) and an updateData `spf-update` (`$self`).

Edit ./src/*.csx and re-run — never hand-edit the base64 blobs.

    python3 core/Workflows/subprocess-fan-in-lab/build-subprocess-fan-in-lab.py
"""

import base64
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parent
TASKS = ROOT.parent.parent / "Tasks" / "subprocess-fan-in-lab"
VERSION = "1.0.7"  # 1.0.0: master reproduction run; 1.0.1: first lab; 1.0.2-1.0.5: the extended cases; 1.0.6/1.0.7: early ends
# Keep SpfSpawnChildMapping.csx LabVersion in step: the mapping pins the child version it starts.
PARTNER_VERSION = "1.0.4"  # 1.0.0: first cross-domain run; 1.0.1/1.0.2: spf-xd-instant-child; 1.0.3/1.0.4: early ends
# Keep SpfSpawnXdChildMapping.csx PartnerVersion in step.
TAGS = ["integration-test", "subprocess-fan-in-lab"]


def code(name):
    raw = (ROOT / "src" / name).read_bytes()
    return {"location": f"./src/{name}", "code": base64.b64encode(raw).decode()}


def label(text):
    return [{"language": "en-US", "label": text}]


def ref(key):
    return {"key": key, "domain": "core", "flow": "sys-tasks", "version": VERSION}


def transition(key, target, trigger_type, text, rule=None, tasks=None):
    t = {
        "key": key,
        "target": target,
        "triggerType": trigger_type,
        "versionStrategy": "Minor",
        "labels": label(text),
    }
    if trigger_type == 1:
        if rule:
            t["rule"] = code(rule)
        else:
            t["triggerKind"] = 10  # default automatic transition: no rule, fires once the state settles
    if tasks:
        t["onExecutionTasks"] = tasks
    return t


def state(key, state_type, sub_type, text, transitions=None, on_entries=None, wake=None, sub_flow=None):
    s = {
        "key": key,
        "stateType": state_type,
        "subType": sub_type,
        "versionStrategy": "Major",
        "labels": label(text),
        "view": None,
        "subFlow": sub_flow,
        "onEntries": on_entries or [],
        "onExits": [],
        "transitions": transitions or [],
    }
    if wake:
        s["wakeOnSubProcessEnd"] = wake  # vnext#1259: the SubProcess child flows whose ends re-evaluate this state
    return s


def well_known(key, target, text):
    return {
        "key": key,
        "target": target,
        "triggerType": 0,
        "versionStrategy": "Minor",
        "labels": label(text),
        "onExecutionTasks": [],
    }


def parent_extra(**more):
    """The reserved cancel and an updateData every parent declares; cancelled parents end in spf-cancelled."""
    return {"cancel": well_known("cancel", "spf-cancelled", "Cancel"),
            "updateData": well_known("spf-update", "$self", "Update data"),
            **more}


def envelope(key, tags, text, states, extra=None):
    attributes = {
        "type": "F",
        "timeout": None,
        "labels": label(text),
        "functions": [],
        "features": [],
        "extensions": [],
        "startTransition": {
            "key": "start",
            "target": states[0]["key"],
            "triggerType": 0,
            "versionStrategy": "Major",
            "labels": label("Start"),
        },
        "states": states,
    }
    attributes.update(extra or {})
    return {
        "key": key,
        "flow": "sys-flows",
        "flowVersion": "1.0.0",
        "domain": "core",
        "version": VERSION,
        "tags": [*TAGS, *tags],
        "attributes": attributes,
    }


def task(key, task_type, config, text):
    return {
        "key": key,
        "version": VERSION,
        "domain": "core",
        "flow": "sys-tasks",
        "flowVersion": "1.0.0",
        "tags": [*TAGS, text],
        "attributes": {"type": task_type, "config": config},
    }


SPAWN = [{"order": 1, "task": ref("spf-spawn-children"), "mapping": code("SpfSpawnChildMapping.csx")}]


def spawning(next_state):
    return state("spf-spawning", 1, 0, "Spawning (one SubProcess per item)",
                 [transition("spawned", next_state, 1, "Spawned")], on_entries=SPAWN)


def gate(extra_transitions=None, wake=("spf-child",), rule="SpfAllSettledRule.csx", sub_type=0):
    return state("spf-waiting", 2, sub_type, "Waiting for every child",
                 [transition("all-done", "spf-collected", 1, "All children ended", rule=rule),
                  *(extra_transitions or [])],
                 wake=list(wake) if wake else None)


def cancelled():
    return state("spf-cancelled", 3, 7, "Cancelled")


def collected():
    return state("spf-collected", 3, 1, "Collected")


def sub_flow(process_key, mapping):
    return {"type": "S",
            "process": {"key": process_key, "domain": "core", "version": VERSION, "flow": "sys-flows"},
            "mapping": code(mapping)}


def timer_transition(key, target, text, seconds_path):
    return {
        "key": key,
        "target": target,
        "triggerType": 2,
        "versionStrategy": "Minor",
        "labels": label(text),
        "timer": {"location": "dynamicExpresso", "encoding": "NAT",
                  "code": f"TimeSpan.FromSeconds(data.{seconds_path}.AsDouble())"},
        "onExecutionTasks": [],
    }


def worker_child(key, text):
    return envelope(
        key,
        ["child"],
        text,
        [
            state("spf-working", 1, 0, "Working (ended by the test)",
                  [transition("finish", "spf-finished", 0, "Finish"),
                   transition("boom", "spf-finished", 0, "Boom (faults)",
                              tasks=[{"order": 1, "task": ref("spf-boom"), "mapping": code("SpfBoomMapping.csx")}])]),
            state("spf-finished", 3, 1, "Finished"),
            state("spf-cancelled", 3, 7, "Cancelled"),
        ],
        extra={"cancel": well_known("cancel", "spf-cancelled", "Cancel")},
    )


child = worker_child("spf-child", "SubProcess Fan-In Lab child")
other_child = worker_child("spf-other-child", "SubProcess Fan-In Lab child of a flow no gate lists")

instant_child = envelope(
    "spf-instant-child",
    ["child"],
    "SubProcess Fan-In Lab child that ends at once",
    [state("spf-instant-working", 1, 0, "Working (ends at once)", [transition("done", "spf-finished", 1, "Done")]),
     state("spf-finished", 3, 1, "Finished")],
)

instant_boom_child = envelope(
    "spf-instant-boom-child",
    ["child"],
    "SubProcess Fan-In Lab child that faults at once",
    [state("spf-instant-working", 1, 0, "Working (faults at once)",
           [transition("boom", "spf-finished", 1, "Boom (faults)",
                       tasks=[{"order": 1, "task": ref("spf-boom"), "mapping": code("SpfBoomMapping.csx")}])]),
     state("spf-finished", 3, 1, "Finished")],
)

holder = envelope(
    "spf-holder",
    ["child"],
    "SubProcess Fan-In Lab S SubFlow the detour parent waits in",
    [state("spf-held", 1, 0, "Held (ended by the test)", [transition("release", "spf-released", 0, "Release")]),
     state("spf-released", 3, 1, "Released")],
)

parent = envelope(
    "spf-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate parks Busy)",
    [spawning("spf-waiting"), gate(), collected(), cancelled()],
    extra=parent_extra(sharedTransitions=[{
        "key": "report",
        "target": "$self",
        "triggerType": 0,
        "versionStrategy": "Minor",
        "labels": label("Report (hand-built gate)"),
        "availableIn": ["spf-waiting"],
    }]),
)

mixed_parent = envelope(
    "spf-mixed-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate rests Active)",
    [spawning("spf-waiting"),
     gate([transition("abort", "spf-aborted", 0, "Abort")]),
     collected(),
     state("spf-aborted", 3, 7, "Aborted"),
     cancelled()],
    extra=parent_extra(),
)

unwatched_parent = envelope(
    "spf-unwatched-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate does not opt in)",
    [spawning("spf-waiting"), gate(wake=None), collected(), cancelled()],
    extra=parent_extra(),
)

idle_parent = envelope(
    "spf-idle-parent",
    ["parent"],
    "SubProcess Fan-In Lab parent (waits on nothing)",
    [spawning("spf-idle"),
     state("spf-idle", 2, 0, "Idle", [transition("close", "spf-closed", 0, "Close")]),
     state("spf-closed", 3, 1, "Closed"),
     cancelled()],
    extra=parent_extra(),
)

busy_parent = envelope(
    "spf-busy-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate is a Busy-subtype state)",
    [spawning("spf-waiting"), gate(sub_type=5), collected(), cancelled()],
    extra=parent_extra(),
)

timed_parent = envelope(
    "spf-timed-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate with a manual abort and a give-up timer)",
    [spawning("spf-waiting"),
     gate([transition("abort", "spf-aborted", 0, "Abort"),
           timer_transition("give-up", "spf-timed-out", "Give up", "giveUpSeconds")]),
     collected(),
     state("spf-aborted", 3, 7, "Aborted"),
     state("spf-timed-out", 3, 8, "Timed out"),
     cancelled()],
    extra=parent_extra(),
)

detour_parent = envelope(
    "spf-detour-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (waits in an S SubFlow before the gate)",
    [spawning("spf-holding"),
     state("spf-holding", 4, 0, "Holding (S SubFlow)", [transition("held", "spf-waiting", 1, "Held")],
           sub_flow=sub_flow("spf-holder", "SpfHolderMapping.csx")),
     gate(), collected(), cancelled()],
    extra=parent_extra(),
)

throwing_parent = envelope(
    "spf-throwing-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate rule throws once a child ended)",
    [spawning("spf-waiting"), gate(rule="SpfThrowOnWakeRule.csx"), collected(), cancelled()],
    extra=parent_extra(),
)

all_children_parent = envelope(
    "spf-all-children-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate counts every child, woken by spf-child only)",
    [spawning("spf-waiting"),
     gate(rule="SpfAllChildrenRule.csx", wake=("spf-child", "spf-instant-child", "spf-instant-boom-child")),
     collected(), cancelled()],
    extra=parent_extra(),
)

parallel_parent = envelope(
    "spf-parallel-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (children spawned 4 at a time)",
    [state("spf-spawning", 1, 0, "Spawning (4 SubProcess children at a time)",
           [transition("spawned", "spf-waiting", 1, "Spawned")],
           on_entries=[{"order": 1, "task": ref("spf-spawn-children-parallel"), "mapping": code("SpfSpawnChildMapping.csx")}]),
     gate(rule="SpfAllChildrenRule.csx", wake=("spf-child", "spf-instant-child", "spf-instant-boom-child")),
     collected(), cancelled()],
    extra=parent_extra(),
)

grandparent = envelope(
    "spf-grandparent",
    ["parent"],
    "SubProcess Fan-In Lab grandparent (the gate lives in its S SubFlow)",
    [state("spf-begin", 1, 0, "Begin", [transition("begin", "spf-nesting", 1, "Begin")]),
     state("spf-nesting", 4, 0, "Nesting (S SubFlow spf-parent)", [transition("nested", "spf-done", 1, "Nested")],
           sub_flow=sub_flow("spf-parent", "SpfNestedParentMapping.csx")),
     state("spf-done", 3, 1, "Done"),
     cancelled()],
    extra=parent_extra(),
)

xd_parent = envelope(
    "spf-xd-parent",
    ["parent", "fan-in", "cross-domain"],
    "SubProcess Fan-In Lab cross-domain parent (children in partner)",
    [state("spf-spawning", 1, 0, "Spawning (one partner SubProcess per item)",
           [transition("spawned", "spf-waiting", 1, "Spawned")],
           on_entries=[{"order": 1, "task": ref("spf-spawn-xd-children"), "mapping": code("SpfSpawnXdChildMapping.csx")}]),
     gate(wake=("spf-xd-child", "spf-xd-instant-child", "spf-xd-instant-boom-child"), rule="SpfXdAllSettledRule.csx"),
     collected(), cancelled()],
    extra=parent_extra(),
)

xd_impatient_parent = envelope(
    "spf-xd-impatient-parent",
    ["parent", "fan-in", "cross-domain"],
    "SubProcess Fan-In Lab cross-domain parent whose partner child outlasts the start call",
    [state("spf-spawning", 1, 0, "Spawning (one partner SubProcess per item; the start call times out)",
           [transition("spawned", "spf-waiting", 1, "Spawned")],
           on_entries=[{"order": 1, "task": ref("spf-spawn-xd-children-impatient"),
                        "mapping": code("SpfSpawnXdChildMapping.csx")}]),
     gate(wake=("spf-xd-child", "spf-xd-instant-child", "spf-xd-slow-child"), rule="SpfXdAllSettledRule.csx"),
     collected(), cancelled()],
    extra=parent_extra(),
)

xd_subflow_parent = envelope(
    "spf-xd-subflow-parent",
    ["parent", "cross-domain"],
    "SubProcess Fan-In Lab cross-domain parent whose S SubFlow child (partner) faults at once",
    [state("spf-begin", 1, 0, "Begin", [transition("begin", "spf-nesting", 1, "Begin")]),
     state("spf-nesting", 4, 0, "Nesting (S SubFlow spf-xd-instant-boom-child in partner)",
           [transition("nested", "spf-done", 1, "Nested")],
           sub_flow={"type": "S",
                     "process": {"key": "spf-xd-instant-boom-child", "domain": "partner", "version": PARTNER_VERSION,
                                 "flow": "sys-flows"},
                     "mapping": code("SpfHolderMapping.csx")}),
     state("spf-done", 3, 1, "Done"),
     cancelled()],
    extra=parent_extra(),
)

tasks = [
    task("spf-spawn-children", "21", {
        "mode": "inline",
        "itemsPath": "$.items",
        "itemAlias": "child",
        "task": ref("spf-start-child"),
        # Sequential on purpose: starting SubProcess children from one parent in parallel fails today
        # ("Operations that change non-concurrent collections must have exclusive access", 7 of 8 items,
        # measured 2026-11-30 on 2f53f944) — a separate defect, kept out of this lab.
        "execution": {"maxDegreeOfParallelism": 1, "itemTimeoutSeconds": 30, "batchTimeoutSeconds": 120},
        "join": {"policy": "all", "resultKey": "spawned", "ordered": True},
    }, "fan-out"),
    task("spf-spawn-children-parallel", "21", {
        "mode": "inline",
        "itemsPath": "$.items",
        "itemAlias": "child",
        "task": ref("spf-start-child"),
        "execution": {"maxDegreeOfParallelism": 4, "itemTimeoutSeconds": 30, "batchTimeoutSeconds": 120},
        "join": {"policy": "all", "resultKey": "spawned", "ordered": True},
    }, "fan-out"),
    task("spf-start-child", "14", {"domain": "core", "flow": "spf-child", "version": VERSION}, "subprocess"),  # the mapping sets flow/domain per item
    task("spf-boom", "7", {}, "script"),
    task("spf-spawn-xd-children", "21", {
        "mode": "inline",
        "itemsPath": "$.items",
        "itemAlias": "child",
        "task": ref("spf-start-xd-child"),
        "execution": {"maxDegreeOfParallelism": 1, "itemTimeoutSeconds": 30, "batchTimeoutSeconds": 120},
        "join": {"policy": "all", "resultKey": "spawned", "ordered": True},
    }, "fan-out"),
    task("spf-start-xd-child", "14",
         {"domain": "partner", "flow": "spf-xd-child", "version": PARTNER_VERSION, "useDapr": True, "timeoutSeconds": 30},
         "subprocess"),
    task("spf-spawn-xd-children-impatient", "21", {
        "mode": "inline",
        "itemsPath": "$.items",
        "itemAlias": "child",
        "task": ref("spf-start-xd-child-impatient"),
        "execution": {"maxDegreeOfParallelism": 1, "itemTimeoutSeconds": 30, "batchTimeoutSeconds": 120},
        "join": {"policy": "all", "resultKey": "spawned", "ordered": True},
    }, "fan-out"),
    task("spf-start-xd-child-impatient", "14",
         {"domain": "partner", "flow": "spf-xd-slow-child", "version": PARTNER_VERSION, "useDapr": True, "timeoutSeconds": 120},
         "subprocess"),
]

for flow in (child, other_child, instant_child, instant_boom_child, holder, parent, mixed_parent, unwatched_parent,
             idle_parent, busy_parent, timed_parent, detour_parent, throwing_parent, all_children_parent, parallel_parent,
             grandparent, xd_parent, xd_impatient_parent, xd_subflow_parent):
    (ROOT / f"{flow['key']}.json").write_text(json.dumps(flow, indent=2, ensure_ascii=False) + "\n")

TASKS.mkdir(parents=True, exist_ok=True)
for t in tasks:
    (TASKS / f"{t['key']}.json").write_text(json.dumps(t, indent=2, ensure_ascii=False) + "\n")


# ── partner side (cross-domain) ─────────────────────────────────────────────
PARTNER = ROOT.parent.parent.parent / "partner"


def partner(component):
    component = json.loads(json.dumps(component))
    component["domain"] = "partner"
    component["version"] = PARTNER_VERSION
    return component


def partner_ref(key):
    return {"key": key, "domain": "partner", "flow": "sys-tasks", "version": PARTNER_VERSION}


xd_child = partner(envelope(
    "spf-xd-child",
    ["child", "cross-domain"],
    "SubProcess Fan-In Lab cross-domain child (partner)",
    [state("spf-working", 1, 0, "Working (ended by the test)", [transition("finish", "spf-finished", 0, "Finish")]),
     state("spf-finished", 3, 1, "Finished"),
     state("spf-cancelled", 3, 7, "Cancelled")],
    extra={"cancel": well_known("cancel", "spf-cancelled", "Cancel")},
))

xd_instant_child = partner(envelope(
    "spf-xd-instant-child",
    ["child", "cross-domain"],
    "SubProcess Fan-In Lab cross-domain child that ends at once (partner)",
    [state("spf-instant-working", 1, 0, "Working (ends at once)", [transition("done", "spf-finished", 1, "Done")]),
     state("spf-finished", 3, 1, "Finished")],
))

xd_instant_boom_child = partner(envelope(
    "spf-xd-instant-boom-child",
    ["child", "cross-domain"],
    "SubProcess Fan-In Lab cross-domain child that faults at once (partner)",
    [state("spf-instant-working", 1, 0, "Working (faults at once)",
           [transition("boom", "spf-finished", 1, "Boom (faults)",
                       tasks=[{"order": 1, "task": partner_ref("spf-xd-boom"), "mapping": code("SpfBoomMapping.csx")}])]),
     state("spf-finished", 3, 1, "Finished")],
))

xd_slow_child = partner(envelope(
    "spf-xd-slow-child",
    ["child", "cross-domain"],
    "SubProcess Fan-In Lab cross-domain child whose start waits before it ends (partner)",
    [state("spf-slow-working", 1, 0, "Working (waits 65 s, then ends)",
           [transition("done", "spf-finished", 1, "Done",
                       tasks=[{"order": 1, "task": partner_ref("spf-xd-sleep"), "mapping": code("SpfSleepMapping.csx")}])]),
     state("spf-finished", 3, 1, "Finished")],
))

xd_partner_parent = partner(envelope(
    "spf-xd-partner-parent",
    ["parent", "fan-in", "cross-domain"],
    "SubProcess Fan-In Lab cross-domain parent in partner (children in core)",
    [state("spf-spawning", 1, 0, "Spawning (one core SubProcess per item)",
           [transition("spawned", "spf-waiting", 1, "Spawned")],
           on_entries=[{"order": 1, "task": partner_ref("spf-xd-spawn-core-children"),
                        "mapping": code("SpfSpawnXdChildMapping.csx")}]),
     gate(wake=("spf-child", "spf-instant-child"), rule="SpfXdAllSettledRule.csx"), collected(), cancelled()],
    extra=parent_extra(),
))

partner_tasks = [partner(t) for t in (
    task("spf-xd-spawn-core-children", "21", {
        "mode": "inline",
        "itemsPath": "$.items",
        "itemAlias": "child",
        "task": partner_ref("spf-xd-start-core-child"),
        "execution": {"maxDegreeOfParallelism": 1, "itemTimeoutSeconds": 30, "batchTimeoutSeconds": 120},
        "join": {"policy": "all", "resultKey": "spawned", "ordered": True},
    }, "fan-out"),
    task("spf-xd-start-core-child", "14",
         {"domain": "core", "flow": "spf-child", "version": VERSION, "useDapr": True, "timeoutSeconds": 30},
         "subprocess"),
    task("spf-xd-boom", "7", {}, "script"),
    task("spf-xd-sleep", "7", {}, "script"),
)]

(PARTNER / "Workflows" / "subprocess-fan-in-xd").mkdir(parents=True, exist_ok=True)
(PARTNER / "Tasks" / "subprocess-fan-in-xd").mkdir(parents=True, exist_ok=True)
for flow in (xd_child, xd_instant_child, xd_instant_boom_child, xd_slow_child, xd_partner_parent):
    (PARTNER / "Workflows" / "subprocess-fan-in-xd" / f"{flow['key']}.json").write_text(
        json.dumps(flow, indent=2, ensure_ascii=False) + "\n")
for t in partner_tasks:
    (PARTNER / "Tasks" / "subprocess-fan-in-xd" / f"{t['key']}.json").write_text(
        json.dumps(t, indent=2, ensure_ascii=False) + "\n")
