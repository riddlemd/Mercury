"""Waits for Mercury's answer to a ``collab_groups`` request and prints it, so its completion wakes the asking chat.

Started by ``collab.start_watcher`` as a background process of the chat that made the request. Mercury writes the answer to
``<id>.result.json`` once the user approved or declined the request (or the change ran). Prints one line worded for the agent and
exits 0 on an answer; exits 1 when none came within the budget.
"""

import argparse
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.dirname(os.path.abspath(__file__))))

from mercury import collab  # noqa: E402

POLL_SECONDS = 5
BUDGET_SECONDS = 6 * 3600
# "approved" only says the user said yes: the answer the agent waits for is how it went.
FINAL = ("done", "declined", "failed")


def watch(path, request_id, poll=POLL_SECONDS, budget=BUDGET_SECONDS, sleep=time.sleep, clock=time.monotonic):
    """``(text, code)``: the worded answer and 0, or why none came and 1."""
    deadline = clock() + budget
    while True:
        try:
            with open(path, "r", encoding="utf-8") as f:
                result = json.load(f)
        except (OSError, ValueError):
            result = {}
        if isinstance(result, dict) and result.get("state") in FINAL:
            return collab.outcome_text(request_id, result), 0
        if clock() >= deadline:
            return "Mercury request %s got no answer yet. Check it with collab_groups status." % request_id, 1
        sleep(poll)


def main(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("--result", required=True)
    parser.add_argument("--id", required=True)
    args = parser.parse_args(argv)
    text, code = watch(args.result, args.id)
    print(text)
    return code


if __name__ == "__main__":
    sys.exit(main())
