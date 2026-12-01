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

Edit ./src/*.csx and re-run — never hand-edit the base64 blobs.

    python3 core/Workflows/subprocess-fan-in-lab/build-subprocess-fan-in-lab.py
"""

import base64
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parent
TASKS = ROOT.parent.parent / "Tasks" / "subprocess-fan-in-lab"
VERSION = "1.0.1"  # 1.0.0 was published by the master reproduction run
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


def state(key, state_type, sub_type, text, transitions=None, on_entries=None, wake=None):
    s = {
        "key": key,
        "stateType": state_type,
        "subType": sub_type,
        "versionStrategy": "Major",
        "labels": label(text),
        "view": None,
        "subFlow": None,
        "onEntries": on_entries or [],
        "onExits": [],
        "transitions": transitions or [],
    }
    if wake:
        s["wakeOnSubProcessEnd"] = wake  # vnext#1259: the SubProcess child flows whose ends re-evaluate this state
    return s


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


def gate(extra_transitions=None, wake=("spf-child",)):
    return state("spf-waiting", 2, 0, "Waiting for every child",
                 [transition("all-done", "spf-collected", 1, "All children ended", rule="SpfAllSettledRule.csx"),
                  *(extra_transitions or [])],
                 wake=list(wake) if wake else None)


child = envelope(
    "spf-child",
    ["child"],
    "SubProcess Fan-In Lab child",
    [
        state("spf-working", 1, 0, "Working (ended by the test)",
              [transition("finish", "spf-finished", 0, "Finish"),
               transition("boom", "spf-finished", 0, "Boom (faults)",
                          tasks=[{"order": 1, "task": ref("spf-boom"), "mapping": code("SpfBoomMapping.csx")}])]),
        state("spf-finished", 3, 1, "Finished"),
        state("spf-cancelled", 3, 7, "Cancelled"),
    ],
    extra={"cancel": {
        "key": "cancel",
        "target": "spf-cancelled",
        "triggerType": 0,
        "versionStrategy": "Minor",
        "labels": label("Cancel"),
        "onExecutionTasks": [],
    }},
)

parent = envelope(
    "spf-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate parks Busy)",
    [spawning("spf-waiting"), gate(), state("spf-collected", 3, 1, "Collected")],
    extra={"sharedTransitions": [{
        "key": "report",
        "target": "$self",
        "triggerType": 0,
        "versionStrategy": "Minor",
        "labels": label("Report (hand-built gate)"),
        "availableIn": ["spf-waiting"],
    }]},
)

mixed_parent = envelope(
    "spf-mixed-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate rests Active)",
    [spawning("spf-waiting"),
     gate([transition("abort", "spf-aborted", 0, "Abort")]),
     state("spf-collected", 3, 1, "Collected"),
     state("spf-aborted", 3, 7, "Aborted")],
)

unwatched_parent = envelope(
    "spf-unwatched-parent",
    ["parent", "fan-in"],
    "SubProcess Fan-In Lab parent (gate does not opt in)",
    [spawning("spf-waiting"), gate(wake=None), state("spf-collected", 3, 1, "Collected")],
)

idle_parent = envelope(
    "spf-idle-parent",
    ["parent"],
    "SubProcess Fan-In Lab parent (waits on nothing)",
    [spawning("spf-idle"),
     state("spf-idle", 2, 0, "Idle", [transition("close", "spf-closed", 0, "Close")]),
     state("spf-closed", 3, 1, "Closed")],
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
    task("spf-start-child", "14", {"domain": "core", "flow": "spf-child", "version": VERSION}, "subprocess"),
    task("spf-boom", "7", {}, "script"),
]

for flow in (child, parent, mixed_parent, unwatched_parent, idle_parent):
    (ROOT / f"{flow['key']}.json").write_text(json.dumps(flow, indent=2, ensure_ascii=False) + "\n")

TASKS.mkdir(parents=True, exist_ok=True)
for t in tasks:
    (TASKS / f"{t['key']}.json").write_text(json.dumps(t, indent=2, ensure_ascii=False) + "\n")
