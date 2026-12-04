#!/usr/bin/env python3
"""Regenerates the json-patch-lab flows from this file and the Jpl*.csx sources in ./src.

    python3 core/Workflows/json-patch-lab/build-json-patch-lab.py

json-patch-lab pins an updateData transition that takes an RFC 6902 JSON Patch document (vnext#1233):

  jpl-plain      no master schema; updateData `jpl-update` declares inputFormat json-patch (no scope) and runs one
                 script task (JplFailOnHeaderMapping: fails when the request carries x-jpl-fail: 1); manual `jpl-touch`
                 (ready → touched, merge body)
  jpl-scoped     updateData json-patch with scope /documents
  jpl-merge      an ordinary (merge) updateData — the control
  jpl-secure     updateData json-patch on a flow whose master schema (jpl-secure-master) holds x-roles / x-masking fields
  jpl-validated  updateData json-patch with a transition schema (jpl-result-schema: caseRef required, a string)
  jpl-protected  updateData json-patch on a flow whose master schema (jpl-protected-master) holds x-encryption (encrypt,
                 hash), x-computed and x-storage fields
  jpl-scoped-validated   updateData json-patch, scope /documents, transition schema jpl-documents-schema (an ARRAY
                 schema: with a scope the transition schema validates the subtree at the scope)
  jpl-secure-validated   updateData json-patch on jpl-secure-master with a closed transition schema (jpl-visible-schema)
                 that leaves audit out: it validates the result as the caller sees it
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


def schema_ref(key):
    return {"key": key, "domain": "core", "version": "1.0.0", "flow": "sys-schemas"}


def state(key, state_type, sub_type, title, transitions):
    return {"key": key, "stateType": state_type, "subType": sub_type, "versionStrategy": "Major", "labels": label(title),
            "view": None, "subFlow": None, "onEntries": [], "onExits": [], "transitions": transitions}


SCRIPT_TASK = {"key": "script-task", "domain": "core", "version": "1.0.0", "flow": "sys-tasks"}


def transition(key, target, title):
    return {"key": key, "target": target, "triggerType": 0, "versionStrategy": "Minor", "labels": label(title),
            "onExecutionTasks": []}


def flow(key, title, input_format=None, master=None, update_schema=None, fail_task=False):
    attributes = {"type": "F", "labels": label(title)}
    if master:
        attributes["schema"] = schema_ref(master)
    update = {"key": "jpl-update", "target": "$self", "triggerType": 0, "versionStrategy": "Minor",
              "labels": label("Update data")}
    if input_format:
        update["inputFormat"] = input_format
    if update_schema:
        update["schema"] = schema_ref(update_schema)
    if fail_task:
        update["onExecutionTasks"] = [{"order": 1, "task": SCRIPT_TASK, "mapping": code("JplFailOnHeaderMapping")}]
    attributes.update({
        "functions": [], "features": [], "extensions": [],
        "startTransition": {"key": "start", "target": "ready", "triggerType": 0, "versionStrategy": "Major",
                            "labels": label("Start")},
        "updateData": update,
        "states": [
            state("ready", 1, 0, "Ready", [transition("jpl-touch", "touched", "Touch (merge body)")]),
            state("touched", 2, 0, "Touched", [transition("jpl-close", "closed", "Close")]),
            state("closed", 3, 1, "Closed", []),
        ],
    })
    return {"key": key, "flow": "sys-flows", "flowVersion": "1.0.0", "domain": "core", "version": "1.0.0",
            "tags": ["integration-test", "json-patch-lab"], "attributes": attributes}


PATCH = {"type": "json-patch"}

FLOWS = {
    "jpl-plain": flow("jpl-plain", "JSON Patch Lab - plain", input_format=PATCH, fail_task=True),
    "jpl-scoped": flow("jpl-scoped", "JSON Patch Lab - scope /documents",
                       input_format={"type": "json-patch", "scope": "/documents"}),
    "jpl-merge": flow("jpl-merge", "JSON Patch Lab - merge updateData (control)"),
    "jpl-secure": flow("jpl-secure", "JSON Patch Lab - field security", input_format=PATCH, master="jpl-secure-master"),
    "jpl-validated": flow("jpl-validated", "JSON Patch Lab - transition schema", input_format=PATCH,
                          update_schema="jpl-result-schema"),
    "jpl-protected": flow("jpl-protected", "JSON Patch Lab - encrypted, hashed, computed and file fields",
                          input_format=PATCH, master="jpl-protected-master"),
    "jpl-scoped-validated": flow("jpl-scoped-validated", "JSON Patch Lab - scope with a transition schema",
                                 input_format={"type": "json-patch", "scope": "/documents"},
                                 update_schema="jpl-documents-schema"),
    "jpl-secure-validated": flow("jpl-secure-validated", "JSON Patch Lab - transition schema sees the caller's view",
                                 input_format=PATCH, master="jpl-secure-master", update_schema="jpl-visible-schema"),
}

for name, definition in FLOWS.items():
    (HERE / f"{name}.json").write_text(json.dumps(definition, indent=2) + "\n")
    print(f"wrote {name}.json")
