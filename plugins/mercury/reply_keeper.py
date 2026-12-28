"""Waits for a group member's answer that didn't come back on its delivery's own wait, and prints it as the outcome that
wakes the asking chat.

Started by ``agent_message.Keeper`` as a background process of the asking chat. ``peer`` mode reads the peer agent's
Bot Chat over the same API and key ``hermes peer`` uses (``GET /api/sessions/<id>/messages``), finds the message by its
ref and waits for the turn after it to end. ``local`` mode reads the delivery's receipt in the member's home
(``bots.live_delivery.read_delivery_result``). Either way it prints one JSON line shaped like Hermes's delivery outcome
(``outcome``, ``status``, ``reply`` or ``error``, ``delivery_id``) and exits 1 when no answer came.
"""

import argparse
import json
import os
import sys
import time

POLL_SECONDS = 15
BUDGET_SECONDS = 6 * 3600
MAX_FAILURES = 40
SILENCE = ("NO_REPLY", "[SILENT]")


def final_answer(rows, ref, seen):
    """``(done, text)`` for the turn that answered the user row carrying ``ref``: done once a later user row closes it,
    or once its last row is a finished answer read unchanged twice in a row (``seen`` keeps the previous read)."""
    at = max((i for i, r in enumerate(rows) if r.get("role") == "user" and ref in str(r.get("content") or "")), default=-1)
    if at < 0:
        return False, None
    turn = rows[at + 1:]
    closed = next((i for i, r in enumerate(turn) if r.get("role") == "user"), None)
    turn = turn if closed is None else turn[:closed]
    answers = [r for r in turn if r.get("role") == "assistant" and str(r.get("content") or "").strip() and not r.get("tool_calls")]
    if closed is not None:
        return True, str(answers[-1].get("content")) if answers else ""
    last = turn[-1] if turn else None
    if last is None or not answers or last is not answers[-1] or last.get("finish_reason") not in ("stop", None):
        seen.clear()
        return False, None
    key = (last.get("id"), str(last.get("content")))
    if seen.get("last") == key:
        return True, key[1]
    seen["last"] = key
    return False, None


def _rows(data):
    rows = [r for r in (data.get("data") or []) if isinstance(r, dict)] if isinstance(data, dict) else []
    stamps = [r.get("timestamp") for r in rows if isinstance(r.get("timestamp"), (int, float))]
    return list(reversed(rows)) if len(stamps) > 1 and stamps[0] > stamps[-1] else rows


def _answered(who, text):
    if not text.strip() or text.strip() in SILENCE:
        return {"status": "settled", "reply": "", "outcome": "%s finished without an answer in its reply (it may have "
                "sent the result to your Bot Chat instead)." % who}
    return {"status": "settled", "reply": text, "outcome": "%s answered." % who}


def _gave_up(who, why):
    return {"status": "failed", "outcome": "%s's answer never came back." % who,
            "error": "agent_message stopped waiting: %s. Do not resend; the answer may still be in its Bot Chat." % why}


def watch(fetch, ref, who, budget, poll, sleep=time.sleep, clock=time.time):
    """``(exit code, outcome)`` once ``fetch()`` (the Bot Chat's latest rows) shows the answer to ``ref``, the peer keeps
    failing, or ``budget`` seconds pass."""
    deadline, seen, failures, last_error = clock() + budget, {}, 0, ""
    while clock() < deadline:
        try:
            done, text = final_answer(fetch(), ref, seen)
            failures = 0
        except Exception as exc:
            done, text, failures, last_error = False, None, failures + 1, str(exc)
            if failures >= MAX_FAILURES:
                return 1, _gave_up(who, "the peer kept failing (%s)" % last_error)
        if done:
            return 0, _answered(who, text)
        sleep(poll)
    return 1, _gave_up(who, "no answer within %d min" % (budget // 60))


def watch_local(read, who, budget, poll, sleep=time.sleep, clock=time.time):
    """``(exit code, outcome)`` once ``read()`` (the delivery's receipt) settles or fails, or ``budget`` seconds pass."""
    deadline = clock() + budget
    while clock() < deadline:
        record = read() or {}
        status = record.get("status")
        if status == "settled":
            return 0, _answered(who, str(record.get("reply") or ""))
        if status and status not in ("queued", "claimed"):
            return 1, {"status": "failed", "outcome": "%s did not answer." % who,
                       "error": str(record.get("error") or status), "reason": record.get("reason")}
        sleep(poll)
    return 1, _gave_up(who, "no answer within %d min" % (budget // 60))


def _boot(hermes, root):
    # The peer registry and its key belong to the machine's root profile, as for `hermes -p <root> peer`.
    os.environ["HERMES_HOME"] = root
    sys.path.insert(0, hermes)
    try:
        import hermes_bootstrap  # noqa: F401
    except Exception:
        pass
    try:
        from hermes_cli.env_loader import load_hermes_dotenv
        load_hermes_dotenv(hermes_home=root)
    except Exception:
        pass  # a key already in the environment still works


def main(argv):
    p = argparse.ArgumentParser()
    p.add_argument("mode", choices=("peer", "local"))
    for name in ("--hermes", "--root", "--agent"):
        p.add_argument(name, required=True)
    for name in ("--delivery", "--peer", "--session", "--ref", "--home"):
        p.add_argument(name, default="")
    p.add_argument("--budget", type=float, default=BUDGET_SECONDS)
    p.add_argument("--poll", type=float, default=POLL_SECONDS)
    a = p.parse_args(argv)
    who = "@%s on peer '%s'" % (a.agent, a.peer) if a.mode == "peer" else "@%s" % a.agent
    _boot(a.hermes, a.root)
    try:
        if a.mode == "peer":
            from hermes_cli.subcommands.peer import _request, _resolve_base, _resolve_peer_target
            peer_name, profile, peer, key = _resolve_peer_target("%s/%s" % (a.peer, a.agent))
            base = _resolve_base(peer, profile, key, peer_name)
            url = "%s/api/sessions/%s/messages?order=latest&limit=200" % (base, a.session)
            code, outcome = watch(lambda: _rows(_request(url, key)), a.ref, who, a.budget, a.poll)
        else:
            from bots.live_delivery import read_delivery_result
            code, outcome = watch_local(lambda: read_delivery_result(a.home, a.delivery), who, a.budget, a.poll)
    except Exception as exc:
        code, outcome = 1, {"status": "failed", "outcome": "%s's answer could not be read." % who,
                            "error": "agent_message could not read the answer: %s" % exc}
    print(json.dumps({**outcome, "to": a.agent, "delivery_id": a.delivery or None}))
    return code


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
