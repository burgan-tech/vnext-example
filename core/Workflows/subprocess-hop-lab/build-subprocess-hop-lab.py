#!/usr/bin/env python3
"""
build-subprocess-hop-lab.py — generates the subprocess-hop-lab flows (single-commit hop Phase 4: the SubProcess
correlation joins the hop flush; an early terminal event is redelivered while a short-TTL pending record lives).

    python3 core/Workflows/subprocess-hop-lab/build-subprocess-hop-lab.py

  sp-early-parent (S1): start -> sp-a --go (manual, SubProcess sync -> sp-early-child)--> sp-b (rests)
                                                    sp-b --finish (manual)--> sp-done
  sp-early-child:       start -> c-init --auto--> c-done   (finishes inside its own start: its terminal event can reach
                                                            the parent before the parent's hop has committed)
  sp-discard (S4):      start -> sd-a --go (manual; order 1 SubProcess sync -> sp-discard-child,
                                               order 2 sp-fail, no boundary)--> sd-b
  sp-discard-child:     same shape as sp-early-child; a separate flow so S4 finds its children by parentId alone.

Edit ./src/*.csx and re-run; publish is version-immutable, so a changed flow needs a patch bump.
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


def task(order, key, mapping):
    return {"order": order, "task": {"key": key, "domain": DOMAIN, "flow": "sys-tasks", "version": "1.0.0"},
            "mapping": code(mapping)}


def transition(key, target, trigger_type=0, tasks=None):
    t = {"key": key, "target": target, "triggerType": trigger_type, "versionStrategy": "Minor",
         "labels": label(key), "onExecutionTasks": tasks or []}
    if trigger_type == 1:
        t["triggerKind"] = 10  # default automatic transition: no rule, fires once the state settles
    return t


def state(key, state_type, transitions=None, sub_type=0):
    return {"key": key, "stateType": state_type, "subType": sub_type, "versionStrategy": "Minor",
            "labels": label(key), "view": None, "subFlow": None, "onEntries": [], "onExits": [],
            "transitions": transitions or []}


def workflow(key, first, states, tags):
    return {
        "key": key, "flow": "sys-flows", "flowVersion": "1.0.0", "domain": DOMAIN, "version": VERSION,
        "tags": ["integration-test", "subprocess-hop-lab"] + tags,
        "attributes": {
            "type": "F", "timeout": None, "labels": label(key), "functions": [], "features": [], "extensions": [],
            "startTransition": {"key": "start", "target": first, "triggerType": 0, "versionStrategy": "Minor",
                                "labels": label("start")},
            "states": states,
        },
    }


def child(key):
    return workflow(key, "c-init", [
        state("c-init", 1, [transition("auto-complete", "c-done", trigger_type=1)]),
        state("c-done", 3, sub_type=1),
    ], ["subprocess", "child"])


flows = [
    workflow("sp-early-parent", "sp-a", [
        state("sp-a", 1, [transition("go", "sp-b", tasks=[task(1, "sp-subprocess", "SphStartEarlyChildMapping.csx")])]),
        state("sp-b", 2, [transition("finish", "sp-done")]),
        state("sp-done", 3, sub_type=1),
    ], ["subprocess", "parent", "s1"]),
    child("sp-early-child"),
    workflow("sp-discard", "sd-a", [
        state("sd-a", 1, [transition("go", "sd-b", tasks=[
            task(1, "sp-subprocess", "SphStartDiscardChildMapping.csx"),
            task(2, "sp-fail", "SphFailMapping.csx"),
        ])]),
        state("sd-b", 2, [transition("finish", "sd-done")]),
        state("sd-done", 3, sub_type=1),
    ], ["subprocess", "parent", "s4", "deliberate-failure"]),
    child("sp-discard-child"),
]

for wf in flows:
    (HERE / f"{wf['key']}.json").write_text(json.dumps(wf, indent=2) + "\n")
    print("wrote", wf["key"])
