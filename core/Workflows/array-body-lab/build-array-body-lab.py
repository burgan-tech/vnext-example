#!/usr/bin/env python3
"""Regenerates the array-body-lab flows from this file and the Abl*.csx sources in ./src.

    python3 core/Workflows/array-body-lab/build-array-body-lab.py

array-body-lab pins what happens to a request body that is not a JSON object (an array, a string, a number, a boolean):

  abl-plain    no master schema, no mapping anywhere: updateData `abl-update`, manual `abl-touch` (ready → touched)
  abl-schema   the same with an open object master schema (abl-lab-schema)
  abl-bad-start     start transition whose mapping (AblArrayOutputMapping) returns an array
  abl-task-output   manual `abl-run-task` (ready → touched) whose script task's output mapping (AblTaskArrayOutputMapping)
                    returns an array
  abl-mapped   (1.0.1) updateData `abl-update` whose mapping (AblCountMapping) takes an array and writes {received: n};
               manual `abl-bad-output` (ready → touched) whose mapping (AblArrayOutputMapping) returns an array
"""

import base64
import json
from pathlib import Path

HERE = Path(__file__).resolve().parent
SRC = HERE / "src"


def code(name):
    return {"location": f"./src/{name}.csx", "code": base64.b64encode((SRC / f"{name}.csx").read_bytes()).decode()}


def label(text):
    return [{"language": "en-US", "label": text}]


def state(key, state_type, sub_type, title, transitions):
    return {"key": key, "stateType": state_type, "subType": sub_type, "versionStrategy": "Major", "labels": label(title),
            "view": None, "subFlow": None, "onEntries": [], "onExits": [], "transitions": transitions}


SCRIPT_TASK = {"key": "script-task", "domain": "core", "version": "1.0.0", "flow": "sys-tasks"}


def transition(key, target, title, mapping=None, task_mapping=None):
    t = {"key": key, "target": target, "triggerType": 0, "versionStrategy": "Minor", "labels": label(title),
         "onExecutionTasks": []}
    if mapping:
        t["mapping"] = code(mapping)
    if task_mapping:
        t["onExecutionTasks"] = [{"order": 1, "task": SCRIPT_TASK, "mapping": code(task_mapping)}]
    return t


def flow(key, title, schema=None, update_mapping=None, touch=("abl-touch", None, "Touch (no mapping, no schema)"),
         version="1.0.0", start_mapping=None, touch_task_mapping=None):
    attributes = {"type": "F", "labels": label(title)}
    if schema:
        attributes["schema"] = {"key": schema, "domain": "core", "version": "1.0.0", "flow": "sys-schemas"}
    update = {"key": "abl-update", "target": "$self", "triggerType": 0, "versionStrategy": "Minor",
              "labels": label("Update data")}
    if update_mapping:
        update["mapping"] = code(update_mapping)
    touch_key, touch_mapping, touch_title = touch
    start = {"key": "start", "target": "ready", "triggerType": 0, "versionStrategy": "Major", "labels": label("Start")}
    if start_mapping:
        start["mapping"] = code(start_mapping)
    attributes.update({
        "functions": [], "features": [], "extensions": [],
        "startTransition": start,
        "updateData": update,
        "states": [
            state("ready", 1, 0, "Ready", [transition(touch_key, "touched", touch_title, touch_mapping, touch_task_mapping)]),
            state("touched", 2, 0, "Touched", [transition("abl-close", "closed", "Close")]),
            state("closed", 3, 1, "Closed", []),
        ],
    })
    return {"key": key, "flow": "sys-flows", "flowVersion": "1.0.0", "domain": "core", "version": version,
            "tags": ["integration-test", "array-body-lab"], "attributes": attributes}


FLOWS = {
    "abl-plain": flow("abl-plain", "Array Body Lab - no master schema"),
    "abl-schema": flow("abl-schema", "Array Body Lab - with master schema", schema="abl-lab-schema"),
    "abl-bad-start": flow("abl-bad-start", "Array Body Lab - start mapping returns an array",
                          start_mapping="AblArrayOutputMapping"),
    "abl-task-output": flow("abl-task-output", "Array Body Lab - task output is an array",
                            touch=("abl-run-task", None, "Run a task whose output is an array"),
                            touch_task_mapping="AblTaskArrayOutputMapping"),
    "abl-mapped": flow("abl-mapped", "Array Body Lab - mapped", update_mapping="AblCountMapping",
                       touch=("abl-bad-output", "AblArrayOutputMapping", "Mapping returns an array"), version="1.0.1"),
}

for name, definition in FLOWS.items():
    (HERE / f"{name}.json").write_text(json.dumps(definition, indent=2) + "\n")
    print(f"wrote {name}.json")
