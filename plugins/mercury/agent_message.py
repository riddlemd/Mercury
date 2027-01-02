"""``agent_message``: any chat of a collaboration-group member can message another member of a group it shares.

Hermes's own ``message_agent`` exists only in a bot's Bot Chat. This tool hands the message to the same Hermes delivery
(``bots.dm_chain.send_gated``: attribution, hop count, repeated-ask guard, the transports, and the background runner whose
completion wakes the asking chat), limited to the members of the groups this agent shares (read from the group store).
When a member keeps the message to answer later (a peer's wait ran out, see ``hermes peer dm``; a local answer outlasted
the runner's wait), ``Keeper`` starts ``reply_keeper.py`` from the wake turn so the answer still reaches the asking chat.
Standard library only; the Hermes pieces are imported when the tool runs, and their absence refuses every call.
"""

import json
import os
import re
import secrets
import shlex
import sys
import time
import logging
import types
from pathlib import Path

from . import identity, rules

TOOL = "agent_message"
TOOLSET = "mercury"
UNSUPPORTED = "agent_message isn't supported by this Hermes version. Do not retry; tell your user."
logger = logging.getLogger(__name__)
KEEPER_SCRIPT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "reply_keeper.py")
LEDGER_DAYS = 3
LEDGER_MAX = 200
# What `hermes peer dm` prints when the peer kept the message in its own Bot Chat (hermes_cli/subcommands/peer.py).
LEFT_THERE = "The reply cannot come back on this call"
_SESSION_IN_TEXT = re.compile(r"\(session ([A-Za-z0-9_.:-]+)\)")
_BLOCK_START = re.compile(r"\[IMPORTANT: Background process (proc_\w+)")

SCHEMA = {
    "name": TOOL,
    "description": (
        "Send a message to another member of a collaboration group you belong to (their `reach` from the group rules, "
        "e.g. tower/desk-bot), from any chat. Same delivery as message_agent: it returns a dispatch ack at once (status queued + "
        "delivery_id), never the reply. Finish your turn; the reply wakes this chat when it arrives, or says why none "
        "came. Compose the message yourself: lead with the point and the concrete ask. Only group members can be reached."),
    "parameters": {
        "type": "object",
        "properties": {
            "target": {"type": "string", "description": "One group member: their `reach` value (machine/profile)."},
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
    found = [m for m in members if m.get("profile") or m.get("reach")]
    for m in found:
        # A member without a reach is addressed as Mercury shows it.
        if not m.get("reach"):
            m["reach"] = "%s/%s" % (str(m.get("machine") or "").strip().lower(), m.get("profile"))
    return found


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
    """``(route, member)`` for the group member ``target`` names (its reach, else its profile): the route is what Hermes's
    delivery takes, ``<peer>/<profile>`` on another machine and the bare profile on this one. ``(None, why)`` otherwise."""
    want = str(target or "").strip().lstrip("@").lower()
    if not want:
        return None, "target is required: one member of a group you belong to."
    if "," in want:
        return None, "agent_message reaches one member per call; send one message to each."
    hits = [m for _g, m in members if want == str(m.get("reach", "")).lower()]
    if not hits:
        hits = [m for _g, m in members if str(m.get("profile", "")).lower() == want]
    if not hits:
        names = sorted({str(m.get("reach")) for _g, m in members if str(m.get("profile", "")) != me})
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
                  "another bot." % (member.get("reach"), machine))


def own_reach(member, members, me, root, hostname_fn=identity.hostname):
    """The sender's ``reach`` in a group it shares with ``member`` (the address that member's group file lists for it, so
    the one the receiving machine can message back), or None when no shared group lists the sender on this machine."""
    shared = {g for g, m in members if m is member}
    mine = identity.my_members({"members": [m for g, m in members if g in shared]}, me, root, hostname_fn)
    return next((str(m["reach"]) for m in mine if m.get("reach")), None)


REPLY_TO = "Reply to: "
THIS_MACHINE = " (this machine)"
_REPLY_TO_LINE = re.compile(r"^[ \t]*reply to:", re.IGNORECASE | re.MULTILINE)
# Hermes's own peer-target shape (bots/dm_delivery.py _PEER_TARGET_RE), so a name counts as a peer exactly when Hermes sends it there.
_PEER_TARGET = re.compile(r"^([a-z0-9][a-z0-9_-]{0,63})/([a-zA-Z0-9][a-zA-Z0-9_-]{0,63})$")


def peer_targets(target, peers):
    """``[(peer, agent)]`` for a ``message_agent`` target when every comma-separated name is a peer route (``<peer>/<agent>``,
    or a bare registered peer, which reaches that peer's default agent); None when any name stays on this machine."""
    names = [p.strip().lstrip("@") for p in str(target or "").split(",")]
    names = [n for n in names if n]
    if not names:
        return None
    found = []
    for name in names:
        match = _PEER_TARGET.match(name)
        if match and match.group(1) in peers:
            found.append((match.group(1), match.group(2).lower()))
        elif not match and name.lower() in peers:
            found.append((name.lower(), "default"))
        else:
            return None
    return found


def all_local(target, peers):
    """True when a ``message_agent`` target names only agents on this machine: at least one name, none of them a peer route (a
    ``<peer>/<agent>`` shape, even on an unregistered peer, or a bare registered peer). A mixed fan-out is not local."""
    names = [p.strip().lstrip("@") for p in str(target or "").split(",")]
    names = [n for n in names if n]
    return bool(names) and not any(_PEER_TARGET.match(n) or n.lower() in peers for n in names)


def local_address(handle):
    """What a local sender's last line says: its routing handle and that it is on the receiver's own machine."""
    return "%s%s" % (handle, THIS_MACHINE)


def has_reply_to(message):
    return bool(_REPLY_TO_LINE.search(message or ""))


def with_reply_to(message, address):
    return message.rstrip() + "\n\n" + REPLY_TO + address


def reply_address(peer, agent, members, me, root, hostname_fn=identity.hostname):
    """The sender's reach as the group member ``peer/agent`` knows it, or None when that agent shares no group with the sender
    (or its groups list the sender under different reaches): no shared group, no address, never a guessed machine name."""
    want = "%s/%s" % (peer, agent)
    targets = [m for _g, m in members if str(m.get("reach", "")).lower() == want]
    addresses = {own_reach(t, members, me, root, hostname_fn) for t in targets}
    return addresses.pop() if len(addresses) == 1 else None


class ReplyTo:
    """The ``pre_tool_call`` hook. Hermes's ``message_agent`` signs with a bare ``@handle`` and the peer route says nothing of the
    sender's machine, so a group member on a peer gets a last line ``Reply to: <the sender's reach>``. Only the ``message``
    argument changes (the signature is built inside the tool, after this hook); any doubt or error leaves the call as it is."""

    def __init__(self, root_fn, profile_fn, hermes_fn=None, hostname_fn=identity.hostname):
        self._root, self._profile, self._hermes, self._hostname = root_fn, profile_fn, hermes_fn or Hermes.load, hostname_fn

    def __call__(self, tool_name=None, args=None, **_):
        try:
            return self._directive(tool_name, args)
        except Exception:
            return None  # a hook error must never block or change the call

    def _directive(self, tool_name, args):
        if tool_name != "message_agent" or not isinstance(args, dict) or str(args.get("cancel") or "").strip():
            return None
        message = args.get("message")
        if not isinstance(message, str) or not message.strip() or has_reply_to(message):
            return None
        h = self._hermes()
        if h is None:
            return None
        root, me = str(self._root()), self._profile()
        peers = h.peers(Path(root))
        targets = peer_targets(args.get("target"), peers)
        if not targets:
            if not all_local(args.get("target"), peers):
                return None
            # Local delivery: the stamp carries only a bare handle, which the receiver can't place when that handle lives on
            # several of the person's machines, so say the sender is on the receiver's own machine.
            names = [n for n, _d in h.roster(Path(root))]
            return self._modify(h, args, message, local_address(h.handle(me, names)))
        members = group_members(root, me)
        # One body goes to every target of a fan-out, so the line is added only when all of them know the sender by one reach.
        addresses = {reply_address(peer, agent, members, me, root, self._hostname) for peer, agent in targets}
        if len(addresses) != 1 or None in addresses:
            return None
        return self._modify(h, args, message, addresses.pop())

    @staticmethod
    def _modify(h, args, message, address):
        changed = with_reply_to(message, address)
        if len(h.envelope(changed, args.get("constraints") or "", args.get("expecting") or "")) > h.max_chars:
            return None  # the tool would refuse the longer body; the plain message still goes
        return {"action": "modify", "args": {"message": changed}}


class Hermes:
    """The Hermes pieces the delivery needs, gathered once per call; ``load()`` is None when any is missing."""

    _warned = False

    @staticmethod
    def load():
        try:
            from bots.dm_chain import send_gated
            from bots.dm_delivery import MESSAGE_MAX_CHARS, REPLY_COMPLETION_CHARS, Sender
            from bots.roster_probe import NO_REPLY_MARKER, _display_name, _handle, _peers, _roster
            from tools.message_agent_tool import _envelope
            from tools.terminal_tool import terminal_tool
        except Exception as exc:
            # These are private Hermes modules and they move: name the one that did, once, so the refusal has a cause.
            if not Hermes._warned:
                Hermes._warned = True
                logger.warning("mercury agent_message disabled: a Hermes module it needs is missing (%s: %s)", type(exc).__name__, exc)
            return None
        h = Hermes()
        h.send_gated, h.Sender, h.max_chars, h.no_reply_marker = send_gated, Sender, MESSAGE_MAX_CHARS, NO_REPLY_MARKER
        h.display_name, h.handle, h.peers, h.roster, h.envelope = _display_name, _handle, _peers, _roster, _envelope
        h.terminal_tool, h.completion_chars = terminal_tool, REPLY_COMPLETION_CHARS
        h.hermes_dir = os.path.dirname(os.path.dirname(os.path.abspath(sys.modules[send_gated.__module__].__file__)))
        return h


class Tool:
    """The ``agent_message`` handler for one profile; ``root_fn``/``profile_fn`` name the machine's root home and the profile."""

    def __init__(self, root_fn, profile_fn, hermes_fn=Hermes.load, hostname_fn=identity.hostname):
        self._root, self._profile, self._hermes, self._hostname = root_fn, profile_fn, hermes_fn, hostname_fn
        self.ledger = Ledger(root_fn, profile_fn)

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
        members = group_members(str(root), me)
        route, found = resolve(args.get("target"), members, peers, set(roster), me)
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
        # Across machines the receiver's own same-named profile would win a bare @handle, so a peer delivery signs with the
        # sender's reach, which both agent_message and message_agent ('<peer>/<agent>') take as typed. On this machine the
        # bare handle is the address message_agent resolves (it refuses '<this machine>/<profile>' as an unknown peer).
        who = (own_reach(found, members, me, str(root), self._hostname) if "/" in route else None) or h.handle(me, names)
        signature = "Message from \U0001F916 %s (@%s): " % (h.display_name(me, roster.get(me, Path(home)), names), who)
        # A local delivery signs with the bare handle, so the body's last line says it came from this machine (as the hook does
        # for message_agent); the guard's digest keeps the plain body, and a body the line would push past the limit goes without.
        line = "\n\n" + REPLY_TO + local_address(who) if "/" not in route and not has_reply_to(message) else ""
        if len(body + line) > h.max_chars:
            line = ""
        ref = "am-" + secrets.token_hex(4)
        # The ref rides in the delivered text only, never in the guard's digest, so a repeated ask is still caught.
        tail = "\n\n(ref %s)" % ref
        try:
            raw = h.send_gated([route], reply, body,
                               lambda wants: signature + ("" if wants else h.no_reply_marker + " ") + body + line + tail, sender)
        except Exception as exc:
            return _err("agent_message could not send: %s" % exc)
        try:
            ack = json.loads(raw)
        except ValueError:
            return raw
        if reply and isinstance(ack, dict) and ack.get("process_id"):
            machine, _, agent = route.rpartition("/")
            self.ledger.add({"kind": "peer" if machine else "local", "process_id": ack["process_id"],
                             "delivery_id": ack.get("delivery_id"), "ref": ref, "peer": machine, "agent": agent,
                             "home": "" if machine else str(roster.get(agent, "")), "session_id": session_id,
                             "sent_at": time.time()})
        return raw


class Ledger:
    """The replies this profile's chats still wait for: which background runner carries each one, so the wake turn can
    tell its own runner's notice apart. One small JSON file per profile beside the group store."""

    def __init__(self, root_fn, profile_fn):
        self._root, self._profile = root_fn, profile_fn

    def _path(self):
        return os.path.join(str(self._root()), "mercury", "agent-message", self._profile() + ".json")

    def read(self):
        try:
            with open(self._path(), "r", encoding="utf-8") as f:
                rows = json.load(f)
        except (OSError, ValueError):
            return []
        return [r for r in rows if isinstance(r, dict)] if isinstance(rows, list) else []

    def _write(self, rows):
        cutoff = time.time() - LEDGER_DAYS * 86400
        rows = [r for r in rows if (r.get("sent_at") or 0) >= cutoff][-LEDGER_MAX:]
        path = self._path()
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path + ".tmp", "w", encoding="utf-8") as f:
            json.dump(rows, f)
        os.replace(path + ".tmp", path)

    def add(self, row):
        self._write(self.read() + [row])

    def mark(self, process_id, **changes):
        rows = self.read()
        for r in rows:
            if r.get("process_id") == process_id:
                r.update(changes)
        self._write(rows)


class Keeper:
    """The ``pre_llm_call`` hook. When the wake turn's notice says a member kept agent_message's message to answer later
    (a peer's ``hermes peer dm`` gave up waiting, or a local answer outlasted the runner's wait), it starts
    ``reply_keeper.py`` from this turn, so that process's completion wakes this same chat with the answer."""

    def __init__(self, tool, hermes_fn=Hermes.load, script=KEEPER_SCRIPT):
        self._tool, self._hermes, self._script = tool, hermes_fn, script

    def __call__(self, session_id=None, task_id=None, user_message=None, **_):
        text = user_message if isinstance(user_message, str) else ""
        if "Background process" not in text:
            return None
        notes = []
        for row in self._tool.ledger.read():
            if row.get("keeper") or not row.get("process_id"):
                continue
            mode = _left_behind(row, _block(text, row["process_id"]) or "")
            if mode is None:
                continue
            started = self._start(row, mode, task_id)
            self._tool.ledger.mark(row["process_id"], keeper=started or "failed")
            who = "@%s on peer '%s'" % (row["agent"], row["peer"]) if row.get("peer") else "@%s" % row["agent"]
            notes.append(("[agent_message] %s is still answering. agent_message is waiting for that answer and will wake "
                          "this chat with it, or with why it never came. Do not resend; tell your user it's on its way "
                          "and finish your turn." % who) if started else
                         ("[agent_message] %s is still answering in its own Bot Chat, and agent_message could not wait "
                          "for it, so the answer will NOT come back here. Do not resend; tell your user to read it there."
                          % who))
        return {"context": "\n\n".join(notes)} if notes else None

    def _start(self, row, mode, task_id):
        h = self._hermes()
        if h is None:
            return None
        argv = [sys.executable, self._script, mode[0], "--hermes", h.hermes_dir, "--root", str(self._tool._root()),
                "--agent", row["agent"], "--delivery", str(row.get("delivery_id") or "")]
        argv += (["--peer", row["peer"], "--session", mode[1], "--ref", row["ref"]] if mode[0] == "peer"
                 else ["--home", row["home"]])
        try:
            answer = json.loads(h.terminal_tool(shlex.join(argv), background=True, notify_on_complete=True,
                                                task_id=task_id, _host_local=True,
                                                _completion_output_chars=h.completion_chars))
        except Exception:
            return None
        return answer.get("session_id") if isinstance(answer, dict) else None


def _block(text, process_id):
    """One process's block of a (possibly batched) completion notice."""
    starts = [m.start() for m in _BLOCK_START.finditer(text)]
    for i, at in enumerate(starts):
        block = text[at:starts[i + 1] if i + 1 < len(starts) else len(text)]
        if process_id in block.split("\n", 1)[0]:
            return block
    return None


def _left_behind(row, block):
    """``("peer", <its Bot Chat session>)`` or ``("local",)`` when the runner's notice says the answer is still to come;
    None when it carries the answer or a final failure."""
    if row.get("kind") == "peer":
        session = _SESSION_IN_TEXT.search(block)
        return ("peer", session.group(1)) if LEFT_THERE in block and session else None
    at = block.find("\nOutput:\n")
    start = block.find("{", at) if at >= 0 else -1
    try:
        outcome = json.JSONDecoder().raw_decode(block[start:])[0] if start >= 0 else {}
    except ValueError:
        return None
    pending = isinstance(outcome, dict) and outcome.get("status") in ("queued", "claimed")
    return ("local",) if pending and outcome.get("delivery_id") == row.get("delivery_id") else None
