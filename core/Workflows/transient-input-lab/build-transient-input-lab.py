#!/usr/bin/env python3
"""Regenerates transient-input-lab.json and transient-input-lab-parent.json from the Ti*.csx sources in ./src.

    python3 core/Workflows/transient-input-lab/build-transient-input-lab.py

transient-input-lab (vnext#1237) declares request fields as transientInput: used once by a mapping or a task and
never stored.

  start          the start transition declares startSecret (its mapping stores only that it arrived)
  login          declares password and device.pin; the mapping reads both, task 1 sends them to MockLab's echo
                 endpoint (which echoes them back), task 2 has no mapping (its echoed response must not be merged)
  after-login    the automatic hop chained after login: its task reports what a chained hop can see
  login-throws   declares password; the task input mapping throws with the value in the message when it starts
                 with BAD, and when no value arrived (a retry without the value)

transient-input-lab-parent runs transient-input-lab as a SubFlow, so a client's login sent to the parent is proxied
to the child.
"""

import base64
import json
from pathlib import Path

HERE = Path(__file__).resolve().parent
SRC = HERE / "src"
VERSION = "1.0.0"
ECHO = {"key": "ti-echo", "domain": "core", "version": "1.0.0", "flow": "sys-tasks"}
ECHO_DIRECT = {"key": "ti-echo-direct", "domain": "core", "version": "1.0.0", "flow": "sys-tasks"}
START_SCHEMA = {"key": "ti-lab-start", "domain": "core", "version": "1.0.0", "flow": "sys-schemas"}
LOGIN_SCHEMA = {"key": "ti-lab-login", "domain": "core", "version": "1.0.0", "flow": "sys-schemas"}


def code(name):
    return {"location": f"./src/{name}.csx", "code": base64.b64encode((SRC / f"{name}.csx").read_bytes()).decode()}


def labels(text):
    return [{"language": "en-US", "label": text}]


def transition(key, target, label, trigger=0, **extra):
    return {"key": key, "target": target, "triggerType": trigger, "versionStrategy": "Patch",
            "labels": labels(label), "onExecutionTasks": [], **extra}


def state(key, state_type, label, transitions, **extra):
    return {"key": key, "stateType": state_type, "versionStrategy": "Patch", "labels": labels(label),
            "transitions": transitions, **extra}


def workflow(key, label, start, states, tags):
    return {
        "key": key, "flow": "sys-flows", "flowVersion": "1.0.0", "domain": "core", "version": VERSION,
        "tags": ["integration-test", "transient-input-lab", *tags],
        "attributes": {"type": "F", "labels": labels(label), "functions": [], "features": [], "extensions": [],
                       "startTransition": start, "states": states},
    }


lab = workflow(
    "transient-input-lab", "Transient Input Lab",
    transition("start", "ready", "Start", executionType="S", schema=START_SCHEMA,
               transientInput=["startSecret"], mapping=code("TiStartMapping")),
    [
        state("ready", 1, "Ready", [
            transition("login", "logged-in", "Log in (transient password and device pin)",
                       executionType="S", schema=LOGIN_SCHEMA, transientInput=["password", "device.pin"],
                       mapping=code("TiLoginMapping"),
                       onExecutionTasks=[
                           {"order": 1, "task": ECHO, "mapping": code("TiEchoMapping")},
                           {"order": 2, "task": ECHO_DIRECT},
                       ]),
            transition("login-throws", "retried-ok", "Log in, input mapping throws with the value",
                       executionType="S", schema=LOGIN_SCHEMA, transientInput=["password"],
                       onExecutionTasks=[{"order": 1, "task": ECHO, "mapping": code("TiThrowingMapping")}]),
        ]),
        state("logged-in", 2, "Logged in", [
            transition("after-login", "chained", "Chained automatic hop", trigger=1, rule=code("TiAlwaysRule"),
                       onExecutionTasks=[{"order": 1, "task": ECHO, "mapping": code("TiChainProbeMapping")}]),
        ]),
        state("chained", 3, "Chained", []),
        state("retried-ok", 3, "Retried", []),
    ],
    ["transient-input"],
)

parent = workflow(
    "transient-input-lab-parent", "Transient Input Lab - Parent",
    transition("start-parent", "with-child", "Start"),
    [
        state("with-child", 4, "Child (transient-input-lab)", [
            transition("child-done", "parent-done", "Child finished", trigger=1, rule=code("TiAlwaysRule")),
        ], subType=0, subFlow={"type": "S",
                               "process": {"key": "transient-input-lab", "domain": "core", "flow": "sys-flows",
                                           "version": VERSION},
                               "mapping": code("TiParentSubflowMapping")}),
        state("parent-done", 3, "Done", []),
    ],
    ["transient-input", "subflow-proxy"],
)

for doc in (lab, parent):
    (HERE / f"{doc['key']}.json").write_text(json.dumps(doc, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
    print(f"wrote {doc['key']}.json")
