#!/usr/bin/env python3
"""
build-dbcost-lab.py — generates the dbcost-lab reference flows (single-commit-hop phase 0).

    python3 core/Workflows/dbcost-lab/build-dbcost-lab.py

Each flow isolates one shape whose database cost the DbCostLab tests record per request:

  dbcost-manual-hop (F):        start -> m-ready --go (manual, 1 task)--> m-next (rests Active) --finish--> m-done
                                (its start is also the start-sync / start-async measurement)
  dbcost-auto-chain (F):        start -> a-ready --go (manual)--> a-1 --auto--> a-2 --auto--> a-3 --auto--> a-rest
  dbcost-five-tasks (F):        start -> t-ready --go (manual; tasks o1, o2 || o2, o3, o4)--> t-next
  dbcost-subflow-parent (F):    start -> s-ready --go--> s-sub (SubFlow S: dbcost-subflow-child) --auto--> s-rest
  dbcost-subflow-child (S):     start -> c-init --auto--> c-done
  dbcost-subprocess-parent (F): start -> p-ready --go-sync (SubProcess task -> dbcost-subprocess-quick)--> p-rest
                                                 --go-later (SubProcess task -> dbcost-subprocess-later)--> p-rest
  dbcost-subprocess-quick (F):  start -> q-init --auto--> q-done          (child finishes inside the parent's hop)
  dbcost-subprocess-later (F):  start -> l-wait --finish (manual)--> l-done (child finishes on a later request)
  dbcost-history-none (F, history none): start -> h-run [onEntry o1, o2] --auto--> h-done
  dbcost-history-full (F):      the same shape without `history`, the control row

Only script tasks (dbcost-script, type 7) and one SubProcess task (dbcost-subprocess, type 14): no
MockLab, no external dependency — the cost measured is the runtime's own work. Edit ./src/*.csx and
re-run; never hand-edit the base64 blobs. Publish is version-immutable: a changed flow needs a patch bump.
"""

import base64
import json
import pathlib

HERE = pathlib.Path(__file__).resolve().parent
SRC = HERE / "src"
DOMAIN = "core"
VERSION = "1.0.0"
TAGS = ["integration-test", "dbcost-lab"]


def code(name):
    text = (SRC / name).read_text()
    return {"location": f"./src/{name}", "code": base64.b64encode(text.encode()).decode()}


def label(text):
    return [{"language": "en-US", "label": text}]


def task_ref(key):
    return {"key": key, "domain": DOMAIN, "flow": "sys-tasks", "version": VERSION}


def step(order, n, variable_key=None):
    task = {"order": order, "task": task_ref("dbcost-script"), "mapping": code(f"DbcostStep{n}Mapping.csx")}
    if variable_key:
        # Same-order (parallel) tasks of one task key must file their responses under distinct keys,
        # or publish rejects the flow (App:900006).
        task["variableKey"] = variable_key
    return task


def subprocess_task(mapping):
    return {"order": 1, "task": task_ref("dbcost-subprocess"), "mapping": code(mapping)}


def manual(key, target, tasks=None):
    return {
        "key": key, "target": target, "triggerType": 0, "versionStrategy": "Minor",
        "labels": label(key), "onExecutionTasks": tasks or [],
    }


def auto(key, target):
    # Default automatic transition: no rule, fires once the state settles.
    return {
        "key": key, "target": target, "triggerType": 1, "triggerKind": 10, "versionStrategy": "Minor",
        "labels": label(key), "onExecutionTasks": [],
    }


def auto_rule(key, target):
    # Leaving a SubFlow state: same shape subflow-cost-lab uses (unconditional rule).
    return {
        "key": key, "target": target, "triggerType": 1, "versionStrategy": "Minor",
        "labels": label(key), "onExecutionTasks": [], "rule": code("DbcostAlwaysTrueRule.csx"),
    }


def state(key, state_type, sub_type=0, transitions=None, sub_flow=None, on_entries=None):
    return {
        "key": key, "stateType": state_type, "subType": sub_type, "versionStrategy": "Major",
        "labels": label(key), "view": None, "subFlow": sub_flow,
        "onEntries": on_entries or [], "onExits": [], "transitions": transitions or [],
    }


def workflow(key, flow_type, start_target, states, extra_tags=(), history=None):
    attributes = {"type": flow_type}
    if history:
        attributes["history"] = history
    else:
        attributes["timeout"] = None  # a one-shot flow carries no timeout block (hn-oneshot shape)
    attributes |= {
        "labels": label(key),
        "functions": [], "features": [], "extensions": [],
        # Unmapped start transition: the creation stores the payload as the initial data version.
        "startTransition": {
            "key": "start", "target": start_target, "triggerType": 0, "versionStrategy": "Major",
            "labels": label("start"),
        },
        "states": states,
    }
    return {
        "key": key, "flow": "sys-flows", "flowVersion": "1.0.0", "domain": DOMAIN, "version": VERSION,
        "tags": [*TAGS, *extra_tags], "attributes": attributes,
    }


def rest_then_finish(key, done):
    return state(key, 2, transitions=[manual("finish", done)])


flows = [
    workflow("dbcost-manual-hop", "F", "m-ready", [
        state("m-ready", 1, transitions=[manual("go", "m-next", [step(1, 1)])]),
        rest_then_finish("m-next", "m-done"),
        state("m-done", 3, 1),
    ], ["manual-hop", "start"]),

    workflow("dbcost-auto-chain", "F", "a-ready", [
        state("a-ready", 1, transitions=[manual("go", "a-1")]),
        state("a-1", 2, transitions=[auto("auto-1", "a-2")]),
        state("a-2", 2, transitions=[auto("auto-2", "a-3")]),
        state("a-3", 2, transitions=[auto("auto-3", "a-rest")]),
        rest_then_finish("a-rest", "a-done"),
        state("a-done", 3, 1),
    ], ["auto-chain"]),

    workflow("dbcost-five-tasks", "F", "t-ready", [
        state("t-ready", 1, transitions=[manual("go", "t-next", [
            step(1, 1), step(2, 2, "step2"), step(2, 3, "step3"), step(3, 4), step(4, 5),
        ])]),
        rest_then_finish("t-next", "t-done"),
        state("t-done", 3, 1),
    ], ["parallel-tasks"]),

    workflow("dbcost-subflow-child", "S", "c-init", [
        state("c-init", 1, transitions=[auto("auto-complete", "c-done")]),
        state("c-done", 3, 1),
    ], ["subflow", "child"]),

    workflow("dbcost-subflow-parent", "F", "s-ready", [
        state("s-ready", 1, transitions=[manual("go", "s-sub")]),
        state("s-sub", 4, transitions=[auto_rule("sub-done", "s-rest")], sub_flow={
            "type": "S",
            "process": {"key": "dbcost-subflow-child", "domain": DOMAIN, "version": VERSION, "flow": "sys-flows"},
            "mapping": code("DbcostSubFlowMapping.csx"),
        }),
        rest_then_finish("s-rest", "s-done"),
        state("s-done", 3, 1),
    ], ["subflow", "parent"]),

    workflow("dbcost-subprocess-quick", "F", "q-init", [
        state("q-init", 1, transitions=[auto("auto-complete", "q-done")]),
        state("q-done", 3, 1),
    ], ["subprocess", "child"]),

    workflow("dbcost-subprocess-later", "F", "l-wait", [
        state("l-wait", 1, transitions=[manual("finish", "l-done")]),
        state("l-done", 3, 1),
    ], ["subprocess", "child"]),

    workflow("dbcost-subprocess-parent", "F", "p-ready", [
        state("p-ready", 1, transitions=[
            manual("go-sync", "p-rest", [subprocess_task("DbcostSubProcessQuickMapping.csx")]),
            manual("go-later", "p-rest", [subprocess_task("DbcostSubProcessLaterMapping.csx")]),
        ]),
        rest_then_finish("p-rest", "p-done"),
        state("p-done", 3, 1),
    ], ["subprocess", "parent"]),
]


def one_shot(key, history):
    return workflow(key, "F", "h-run", [
        state("h-run", 2, transitions=[auto("auto-done", "h-done")], on_entries=[step(1, 1), step(2, 2)]),
        state("h-done", 3, 1),
    ], ["one-shot"] + (["history-none"] if history else []), history=history)


flows += [one_shot("dbcost-history-none", "none"), one_shot("dbcost-history-full", None)]

for wf in flows:
    (HERE / f"{wf['key']}.json").write_text(json.dumps(wf, indent=2) + "\n")
    print("wrote", wf["key"])
