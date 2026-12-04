#!/usr/bin/env python3
"""
build-instance-get-etag-lab.py — generates the instance-get-etag-lab flows (single-commit hop Phase 5A: the instance
data head on the instance row, the instance GET's 304 from that row, `?version=` resolved in SQL).

    python3 core/Workflows/instance-get-etag-lab/build-instance-get-etag-lab.py

  ige-plain:    start -> g-a --patch-step (Patch)--> g-b --minor-step (Minor)--> g-c --finish--> g-done
                updateData `touch` -> $self. Data versions: start 1.0.0, patch-step 1.0.1, minor-step 1.1.0.
  ige-secured:  start -> s-a (rests). rowSecurity: role `ige-reader` sees the instances whose `owner` equals the
                caller's `x-ige-owner` header.
  ige-extended: start -> x-a (rests). GetInstance extension `ige-stamp-extension` 1.0.1 (DefinedFlows, MockLab
                `GET api/instance-get-etag/stamp?instance={id}`: a stable stamp per instance until a test moves it).
                1.0.1: the extension sends the instance id (1.0.0 called a route that answered a new guid per call).

Publish is version-immutable, so a changed flow needs a patch bump.
"""

import json
import pathlib

HERE = pathlib.Path(__file__).resolve().parent
DOMAIN = "core"
VERSION = "1.0.0"


def label(text):
    return [{"language": "en-US", "label": text}]


def transition(key, target, strategy="Minor"):
    return {"key": key, "target": target, "triggerType": 0, "versionStrategy": strategy,
            "labels": label(key), "onExecutionTasks": []}


def state(key, state_type, transitions=None, sub_type=0):
    return {"key": key, "stateType": state_type, "subType": sub_type, "versionStrategy": "Minor",
            "labels": label(key), "view": None, "subFlow": None, "onEntries": [], "onExits": [],
            "transitions": transitions or []}


def workflow(key, first, states, tags, version=VERSION, **extra):
    attributes = {
        "type": "F", "timeout": None, "labels": label(key), "functions": [], "features": [], "extensions": [],
        "startTransition": {"key": "start", "target": first, "triggerType": 0, "versionStrategy": "Minor",
                            "labels": label("start")},
        "states": states,
    }
    attributes.update(extra)
    return {"key": key, "flow": "sys-flows", "flowVersion": "1.0.0", "domain": DOMAIN, "version": version,
            "tags": ["integration-test", "instance-get-etag-lab"] + tags, "attributes": attributes}


flows = [
    workflow("ige-plain", "g-a", [
        state("g-a", 1, [transition("patch-step", "g-b", "Patch")]),
        state("g-b", 2, [transition("minor-step", "g-c", "Minor")]),
        state("g-c", 2, [transition("finish", "g-done")]),
        state("g-done", 3, sub_type=1),
    ], ["etag", "version-pin", "updateData"], updateData={
        "key": "touch", "target": "$self", "triggerType": 0, "versionStrategy": "Minor",
        "labels": label("touch"), "onExecutionTasks": [],
    }),
    workflow("ige-secured", "s-a", [state("s-a", 1)], ["etag", "row-security"], rowSecurity={
        "rules": [{"roles": ["ige-reader"],
                   "filter": {"attributes": {"owner": {"eq": "$.context.Headers.x-ige-owner"}}}}],
    }),
    workflow("ige-extended", "x-a", [state("x-a", 1)], ["etag", "extension", "mocklab"], version="1.0.1", extensions=[
        {"key": "ige-stamp-extension", "domain": DOMAIN, "flow": "sys-extensions", "version": "1.0.1"},
    ]),
]

for wf in flows:
    (HERE / f"{wf['key']}.json").write_text(json.dumps(wf, indent=2) + "\n")
    print("wrote", wf["key"])
