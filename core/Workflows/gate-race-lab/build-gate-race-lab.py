#!/usr/bin/env python3
"""
build-gate-race-lab.py — generates the gate-race-lab flows (stranded parked-gate race, vnext PR #1395).

    python3 core/Workflows/gate-race-lab/build-gate-race-lab.py

Both flows have the same shape; they differ in how slow the `to-b` hop is and whether the `set-flag`
updateData runs a task:

  start -> a --to-b (automatic, onExecute: slow MockLab GET)--> b --go (automatic, rule flag == true)--> done
  updateData `set-flag` -> $self

  gate-race-data  (data side, fix D): to-b's task answers after 800 ms; set-flag has NO task (its body
                  {flag: true} is the write). The updateData commits while the chain's hop is in flight; the
                  chain's gate on `b` must still see the flag.
  gate-race-state (state side, fix A — the ContractSigning order): to-b's task answers after 300 ms;
                  set-flag runs a task that answers {flag: true} after 800 ms. The updateData loads `a`, the
                  chain commits `b` and parks, the updateData writes the flag afterwards and must evaluate the
                  gate of the state the instance is actually in.

Before the fix both strand Busy at `b` with the flag in the data and no job left to move them.
MockLab routes: etc/docker/config/seed/gate-race-collection.json. Edit ./src/*.csx and re-run; publish is
version-immutable, so a changed flow needs a patch bump.
"""

import base64
import json
import pathlib

HERE = pathlib.Path(__file__).resolve().parent
SRC = HERE / "src"
DOMAIN = "core"
VERSION = "1.0.0"


def code(name):
    return {"location": f"./src/{name}", "code": base64.b64encode((SRC / name).read_bytes()).decode()}


def label(text):
    return [{"language": "en-US", "label": text}]


def task(key, mapping):
    return {"order": 1, "task": {"key": key, "domain": DOMAIN, "flow": "sys-tasks", "version": "1.0.0"},
            "mapping": code(mapping)}


def state(key, state_type, transitions=None, sub_type=0):
    return {"key": key, "stateType": state_type, "subType": sub_type, "versionStrategy": "Minor",
            "labels": label(key), "view": None, "subFlow": None, "onEntries": [], "onExits": [],
            "transitions": transitions or []}


def workflow(key, slow_task, update_tasks):
    return {
        "key": key, "flow": "sys-flows", "flowVersion": "1.0.0", "domain": DOMAIN, "version": VERSION,
        "tags": ["integration-test", "gate-race-lab", "updateData", "parked-gate"],
        "attributes": {
            "type": "F", "timeout": None, "labels": label(key), "functions": [], "features": [], "extensions": [],
            "startTransition": {"key": "start", "target": "a", "triggerType": 0, "versionStrategy": "Minor",
                                "labels": label("start")},
            "states": [
                state("a", 2, [{
                    # Default automatic transition (no rule): fires as soon as `a` settles.
                    "key": "to-b", "target": "b", "triggerType": 1, "triggerKind": 10, "versionStrategy": "Minor",
                    "labels": label("to-b (slow task)"), "onExecutionTasks": [task(slow_task, "GateRaceSlowMapping.csx")],
                }]),
                state("b", 2, [{
                    # The parked gate: b's only exit is this rule; while it is false the instance rests Busy at b.
                    "key": "go", "target": "done", "triggerType": 1, "versionStrategy": "Minor",
                    "labels": label("go (flag == true)"), "onExecutionTasks": [], "rule": code("GateRaceFlagRule.csx"),
                }]),
                state("done", 3, sub_type=1),
            ],
            "updateData": {
                "key": "set-flag", "target": "$self", "triggerType": 0, "versionStrategy": "Minor",
                "labels": label("set-flag"), "onExecutionTasks": update_tasks,
            },
        },
    }


flows = [
    workflow("gate-race-data", "gate-race-slow-800", []),
    workflow("gate-race-state", "gate-race-slow-300", [task("gate-race-flag-800", "GateRaceFlagMapping.csx")]),
]

for wf in flows:
    (HERE / f"{wf['key']}.json").write_text(json.dumps(wf, indent=2) + "\n")
    print("wrote", wf["key"])
