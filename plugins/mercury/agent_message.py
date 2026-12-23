"""``agent_message``: any chat of a collaboration-group member can message another member of a group it shares.

Hermes's own ``message_agent`` exists only in a bot's Bot Chat. This tool hands the message to the same Hermes delivery
(``bots.dm_chain.send_gated``: attribution, hop count, repeated-ask guard, the transports, and the background runner whose
completion wakes the asking chat), limited to the members of the groups this agent shares (read from the group store).
Standard library only; the Hermes pieces are imported when the tool runs, and their absence refuses every call.
"""

import json
import os
import types
from pathlib import Path

from . import rules

TOOL = "agent_message"
TOOLSET = "mercury"
UNSUPPORTED = "agent_message isn't supported by this Hermes version. Do not retry; tell your user."

SCHEMA = {
    "name": TOOL,
    "description": (
        "Send a message to another member of a collaboration group you belong to (their name or `reach` from the group "
        "rules), from any chat. Same delivery as message_agent: it returns a dispatch ack at once (status queued + "
        "delivery_id), never the reply. Finish your turn; the reply wakes this chat when it arrives, or says why none "
        "came. Compose the message yourself: lead with the point and the concrete ask. Only group members can be reached."),
    "parameters": {
        "type": "object",
        "properties": {
            "target": {"type": "string", "description": "One group member: their name or their `reach` value."},
            "message": {"type": "string", "description": "The message you composed for them (no 'Message from' prefix)."},
            "expecting": {"type": "string", "description": "What you need back from them; shown as the reply they owe you."},
            "constraints": {"type": "string", "description": "Limits their answer must respect (scope, length, format)."},
            "expects_reply": {"type": "boolean", "description": "false: notify only, no reply comes back."},
        },
        "required": ["target", "message"],
    },
}


def _err(text):
    return json.dumps({"error": text})


def _unquote(value):
    value = value.strip()
    if len(value) >= 2 and value[0] == value[-1] == '"':
        return value[1:-1].replace('\\"', '"').replace("\\\\", "\\")
    if len(value) >= 2 and value[0] == value[-1] == "'":
        return value[1:-1].replace("''", "'")
    return value


def parse_members(text):
    """The ``members:`` list of a group file's front matter, each member a dict of its scalar fields (Mercury writes one
    field per line, plain or quoted; list fields are skipped)."""
    lines = (text or "").replace("\r\n", "\n").split("\n")
    if not lines or lines[0].strip() != "---":
        return []
    members, current, inside = [], None, False
    for line in lines[1:]:
        if line.strip() == "---":
            break
        if not inside:
            inside = line.rstrip() == "members:"
            continue
        if line and not line[0].isspace():
            break
        stripped = line.strip()
        if stripped.startswith("- "):
            current = {}
            members.append(current)
            stripped = stripped[2:].strip()
        if current is None or ":" not in stripped:
            continue
        key, _, value = stripped.partition(":")
        if not value.strip().startswith("["):
            current[key.strip()] = _unquote(value)
    return [m for m in members if m.get("profile") or m.get("reach")]


def group_members(root, profile):
    """``[(group name, member)]`` for every group the profile has a member file in."""
    found = []
    for entry in rules.entries(root, profile):
        if not (entry["meta"] or entry["rules"]):
            continue  # entries() lists every group in the store; only those with this profile's files are its own
        text = rules._read(os.path.join(str(root), "mercury", "groups", entry["id"], "group.md")) or ""
        found.extend((entry["name"], m) for m in parse_members(text))
    return found


def resolve(target, members, peers, local_profiles, me):
    """``(route, member)`` for the group member ``target`` names (name, reach or profile): the route is what Hermes's
    delivery takes, ``<peer>/<profile>`` on another machine and the bare profile on this one. ``(None, why)`` otherwise."""
    want = str(target or "").strip().lstrip("@").lower()
    if not want:
        return None, "target is required: one member of a group you belong to."
    if "," in want:
        return None, "agent_message reaches one member per call; send one message to each."
    hits = [m for _g, m in members if want in (str(m.get("name", "")).lower(), str(m.get("reach", "")).lower())]
    if not hits:
        hits = [m for _g, m in members if str(m.get("profile", "")).lower() == want]
    if not hits:
        names = sorted({str(m.get("name") or m.get("reach")) for _g, m in members if str(m.get("profile", "")) != me})
        return None, ("'%s' is not a member of a group you belong to, so agent_message can't reach it. Members: %s."
                      % (target, ", ".join(names) or "none"))
    if len({str(m.get("reach", "")).lower() for m in hits}) > 1:
        return None, "'%s' names several members; use their reach value instead." % target
    member = hits[0]
    machine, _, profile = str(member.get("reach", "")).partition("/")
    machine, profile = machine.strip().lower(), (profile or str(member.get("profile") or "")).strip()
    if machine in peers and profile:
        return "%s/%s" % (machine, profile), member
    if profile in local_profiles:
        if profile == me:
            return None, "That is you; pick another member."
        return profile, member
    return None, ("%s isn't reachable yet: this machine has no peer link to '%s'. Tell your user; don't route it through "
                  "another bot." % (member.get("name") or member.get("reach"), machine))


class Hermes:
    """The Hermes pieces the delivery needs, gathered once per call; ``load()`` is None when any is missing."""

    @staticmethod
    def load():
        try:
            from bots.dm_chain import send_gated
            from bots.dm_delivery import MESSAGE_MAX_CHARS, Sender
            from bots.roster_probe import NO_REPLY_MARKER, _display_name, _handle, _peers, _roster
            from tools.message_agent_tool import _envelope
        except Exception:
            return None
        h = Hermes()
        h.send_gated, h.Sender, h.max_chars, h.no_reply_marker = send_gated, Sender, MESSAGE_MAX_CHARS, NO_REPLY_MARKER
        h.display_name, h.handle, h.peers, h.roster, h.envelope = _display_name, _handle, _peers, _roster, _envelope
        return h


class Tool:
    """The ``agent_message`` handler for one profile; ``root_fn``/``profile_fn`` name the machine's root home and the profile."""

    def __init__(self, root_fn, profile_fn, hermes_fn=Hermes.load):
        self._root, self._profile, self._hermes = root_fn, profile_fn, hermes_fn

    def available(self):
        return bool(group_members(self._root(), self._profile()))

    def send(self, args, task_id=None, session_id=None, **_):
        args = args if isinstance(args, dict) else {}
        h = self._hermes()
        if h is None:
            return _err(UNSUPPORTED)
        root, me = Path(str(self._root())), self._profile()
        roster = dict(h.roster(root))
        peers = h.peers(root)
        route, found = resolve(args.get("target"), group_members(str(root), me), peers, set(roster), me)
        if route is None:
            return _err(found)
        message = str(args.get("message") or "").strip()
        if not message:
            return _err("message is required: compose what you want to say to that member.")
        body = h.envelope(message, args.get("constraints") or "", args.get("expecting") or "")
        if len(body) > h.max_chars:
            return _err("message too long (%d chars > %d). Send the essentials; share large content as a file path."
                        % (len(body), h.max_chars))
        reply = str(args.get("expects_reply", True)).strip().lower() not in ("false", "0", "no")
        home = rules.profile_home(str(root), me)
        names = list(roster)
        # Only the session id (the guard's chain key) and "no bot started this turn": an ordinary chat is a person's.
        asker = types.SimpleNamespace(session_id=session_id, _turn_author=None)
        sender = h.Sender(home=home, root=root, me=me, roster_homes=roster, peers=peers, task_id=task_id, agent=asker,
                          teammates=[h.handle(n, names) for n in names if n != me])
        signature = "Message from \U0001F916 %s (@%s): " % (h.display_name(me, roster.get(me, Path(home)), names),
                                                         h.handle(me, names))
        try:
            return h.send_gated([route], reply, body,
                                lambda wants: signature + ("" if wants else h.no_reply_marker + " ") + body, sender)
        except Exception as exc:
            return _err("agent_message could not send: %s" % exc)
