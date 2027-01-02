"""``collab_groups``: every agent's way to see Mercury's collaboration groups and to ask Mercury for a change.

Mercury (the desktop app) keeps collaboration groups in the group store under ``<root home>/mercury/groups`` and manages them. An
agent never edits that store. This module gives every agent (group member or not) a short prompt section saying what the groups
are, and one tool: ``list`` reads the store, ``request`` records a change request that Mercury asks the user to confirm, and
``status`` reads what became of it.

Requests live in ``<root home>/mercury/requests`` of the machine the agent runs on, apart from the store's own folder so they never
race its writes. The plugin writes ``<id>.json`` once; Mercury, which polls every machine it is connected to, writes the outcome to
``<id>.result.json``. One writer per file, so neither side needs a lock. Standard library only.
"""

import json
import logging
import os
import re
import secrets
import time

from . import agent_message, identity, rules

logger = logging.getLogger(__name__)

TOOL = "collab_groups"
TOOLSET = "mercury"
SECTION_ID = "mercury.collab-groups"
MAX_CHARS = 1400
KINDS = ["add_member_new", "add_member_existing", "remove_member", "create_group"]
ACTIONS = ["list", "request", "status"]
STATES = ("pending", "approved", "done", "declined", "failed")
VERSION = 1
WAIT_MESSAGE = "Requested; Mercury will ask the user to confirm."

_REQUEST_ID = re.compile(r"^cr-[0-9a-f]{8}$")
_SCALAR = re.compile(r"^([A-Za-z_][A-Za-z0-9_]*):\s*(.*)$")
_BOARD_KIND = re.compile(r"^\s+kind:\s*(\S+)")

SCHEMA = {
    "name": TOOL,
    "description": (
        "Mercury's collaboration groups (teams of agents across the user's machines; Mercury's own feature, not Hermes group "
        "chats). action=list shows the groups with goal, members, machines and tags. action=request asks Mercury to change one: "
        "add_member_new (create an agent on a machine and add it), add_member_existing (add an agent that exists), remove_member, "
        "create_group. It only records the request: Mercury asks the user to confirm and does the work itself, so never edit "
        "Mercury's store or config files by hand. action=status shows what became of a request."),
    "parameters": {
        "type": "object",
        "properties": {
            "action": {"type": "string", "enum": ACTIONS, "description": "list, request or status."},
            "kind": {"type": "string", "enum": KINDS, "description": "For action=request: what to ask Mercury for."},
            "group": {"type": "string", "description": "The group's name (or id). Not used by create_group."},
            "machine": {"type": "string", "description": "The machine the member runs on, as the group names machines (list shows them)."},
            "name": {"type": "string", "description": "add_member_new: the new agent's name (lower case, letters, digits, - and _). create_group: the group's name."},
            "clone_from": {"type": "string", "description": "add_member_new: an agent on that machine to copy settings and skills from."},
            "profile": {"type": "string", "description": "add_member_existing: the agent that already exists on that machine."},
            "member": {"type": "string", "description": "remove_member: the member's reach (or profile)."},
            "tags": {"type": "array", "items": {"type": "string"}, "description": "What the member covers (operating system, architecture, hardware)."},
            "instructions": {"type": "string", "description": "add_member_new: the new agent's starting instructions, if it needs more than the default identity line."},
            "goal": {"type": "string", "description": "create_group: what the group is for."},
            "repo": {"type": "string", "description": "create_group: owner/name of its repository."},
            "members": {"type": "array", "items": {"type": "object"},
                        "description": "create_group: members to add after it exists, each {machine, name?, clone_from?, profile?, tags?}: a profile means an existing agent, else a new one."},
            "request_id": {"type": "string", "description": "status: one request's id; leave out to list your recent requests."},
        },
        "required": ["action"],
    },
}


def _err(text):
    return json.dumps({"error": text})


# ---- reading the store ----

def _scalar(value):
    value = (value or "").strip()
    return agent_message._unquote(value) if value else ""


def _tags(value):
    value = (value or "").strip()
    if not (value.startswith("[") and value.endswith("]")):
        return []
    return [t for t in (_scalar(p) for p in value[1:-1].split(",")) if t]


def parse_group(text):
    """The header and members of a group file: ``{name, id, goal, repo, home, board, members:[{profile, machine, reach, tags,
    agent_id}]}``; None when the text has no front matter. Members have no display name; ``reach`` is filled from the
    machine and profile when the file has none (Mercury's ``GroupMember.Label``)."""
    lines = (text or "").replace("\r\n", "\n").split("\n")
    if not lines or lines[0].strip() != "---":
        return None
    group = {"name": "", "id": "", "goal": "", "repo": "", "home": "", "board": "", "members": []}
    section, current = None, None
    for line in lines[1:]:
        if line.strip() == "---":
            break
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        if not line[0].isspace():
            section, current = None, None
            match = _SCALAR.match(line)
            if not match:
                continue
            key, value = match.groups()
            if key in ("members", "task_board"):
                section = key
            elif key == "group":
                group["name"] = _scalar(value)
            elif key in ("id", "goal", "repo", "home"):
                group[key] = _scalar(value)
            continue
        if section == "task_board":
            kind = _BOARD_KIND.match(line)
            if kind and not group["board"]:
                group["board"] = _scalar(kind.group(1))
        elif section == "members":
            stripped = line.strip()
            if stripped.startswith("- "):
                current = {}
                group["members"].append(current)
                stripped = stripped[2:].strip()
            match = _SCALAR.match(stripped)
            if current is not None and match:
                key, value = match.groups()
                current[key] = _tags(value) if key == "tags" else _scalar(value)
    members = []
    for m in group["members"]:
        if not (m.get("profile") or m.get("reach")):
            continue
        profile = str(m.get("profile") or str(m.get("reach")).partition("/")[2])
        machine = str(m.get("machine") or str(m.get("reach") or "").partition("/")[0])
        member = {"profile": profile, "machine": machine, "reach": label(m.get("reach"), machine, profile), "tags": list(m.get("tags") or [])}
        if m.get("agent_id"):
            member["agent_id"] = str(m.get("agent_id"))
        members.append(member)
    group["members"] = members
    return group


def label(reach, machine, profile):
    """How a member is shown and addressed: its ``reach``, else ``<machine in lower case>/<profile>`` (Mercury's
    ``GroupMembership.Reach``)."""
    reach = str(reach or "").strip()
    return reach or "%s/%s" % (str(machine or "").strip().lower(), profile)


def read_groups(root):
    """Every readable group in the store on this machine, by name; ``id`` falls back to the folder name."""
    groups_dir = os.path.join(str(root), "mercury", "groups")
    try:
        ids = sorted(os.listdir(groups_dir))
    except OSError:
        return []
    found = []
    for folder in ids:
        if not rules._STORE_ID.match(folder):
            continue
        group = parse_group(rules._read(os.path.join(groups_dir, folder, "group.md")))
        if group is None:
            continue
        group["id"] = group["id"] or folder
        group["name"] = group["name"] or group["id"]
        # Mercury marks the meta of a copy it keeps on a machine with no member; the copy is read-only and only tells agents the group exists.
        group["read_only_copy"] = rules._meta(os.path.join(groups_dir, folder, "meta.json")).get("mirror") == "read-only"
        found.append(group)
    return sorted(found, key=lambda g: (g["name"].casefold(), g["id"]))


def _slug(text):
    return re.sub(r"[^a-z0-9]+", "-", str(text).casefold()).strip("-")


def find_group(groups, wanted):
    wanted = str(wanted or "").strip()
    if not wanted:
        return None
    key = wanted.casefold()
    for g in groups:
        if key in (g["name"].casefold(), g["id"].casefold()) or _slug(wanted) == _slug(g["name"]):
            return g
    return None


# ---- the prompt section ----

HEAD = (
    "Mercury collab groups are Mercury's own feature (not Hermes group chats): named teams of agents on the user's machines, "
    "kept by the Mercury desktop app. Mercury manages them. Never edit their files (the mercury/ folder in the Hermes home) or "
    "Mercury's config by hand, and don't dig through them: use the collab_groups tool. list shows the groups; request asks "
    "Mercury to add or remove a member or create a group (Mercury asks the user to confirm); status tells how a request went.")
NONE = "No groups are known on this machine (a group may still exist on another one: list/request check with Mercury)."


def copy_kind(group, root, hostname_fn=identity.hostname):
    """``read-only`` for a group this machine holds only so its agents know it exists (Mercury marked it, or no member of it is on this
    machine), else ``mirror``: the machine hosts a member, whose board section is edited here."""
    if group.get("read_only_copy"):
        return "read-only"
    hosted = any(identity.is_this_machine(m["machine"] or m["reach"].partition("/")[0], root, hostname_fn) for m in group["members"])
    return "mirror" if hosted else "read-only"


def _group_line(group, room, note=""):
    members = [m["reach"] for m in group["members"]]
    goal = " ".join(group["goal"].split())
    head = "- %s%s%s: " % (group["name"], (" — " + goal[:60] + ("…" if len(goal) > 60 else "")) if goal else "", note)
    shown = []
    for i, member in enumerate(members):
        rest = len(members) - i - 1
        trial = head + ", ".join(shown + [member]) + (" +%d more" % rest if rest else "")
        if len(trial) > room and shown:
            return head + ", ".join(shown) + " +%d more" % (len(members) - len(shown))
        shown.append(member)
    return head + ", ".join(shown) if shown else head + "no members"


def awareness(root, hostname_fn=identity.hostname):
    """The text of the always-on section: what collab groups are, who manages them, the tool, and one line per group. Content
    depends only on the store, so a session's prompt changes only when a group does."""
    groups = read_groups(root)
    if not groups:
        return HEAD + "\n" + NONE
    lines, used = [], len(HEAD) + 1
    for i, group in enumerate(groups):
        left = len(groups) - i
        reserve = len("+%d more groups: use list." % left) + 1
        room = min(300, MAX_CHARS - used - reserve - 1)
        if room < 60:
            lines.append("+%d more groups: use list." % left)
            break
        line = _group_line(group, room, " (read-only copy here)" if copy_kind(group, root, hostname_fn) == "read-only" else "")[:room]
        lines.append(line)
        used += len(line) + 1
    return HEAD + "\n" + "\n".join(lines)


def section_renderer(root_fn, hostname_fn=identity.hostname):
    def render_section(session_info):
        return awareness(root_fn(), hostname_fn)
    return render_section


# ---- the tool ----

def _clean_tags(tags):
    return [t.strip().lower() for t in tags if isinstance(t, str) and t.strip()] if isinstance(tags, list) else []


def _text(args, key):
    return str(args.get(key) or "").strip()


def _machines(groups, peers):
    """Every machine a group names or a peer link reaches, ``{lower case: as written}``."""
    known = {}
    for g in groups:
        for m in g["members"]:
            for name in (m["machine"], m["reach"].partition("/")[0]):
                if name:
                    known.setdefault(name.casefold(), name)
    for name in peers or []:
        known.setdefault(str(name).casefold(), str(name))
    return known


def _same_member(m, profile, machine):
    return m["profile"].casefold() == profile.casefold() and m["machine"].casefold() == machine.casefold()


def start_watcher(request_id, path, task_id):
    """Starts the background process whose completion wakes the asking chat when Mercury has answered; False when Hermes
    can't run one from here (the agent then polls ``status``)."""
    try:
        from tools.terminal_tool import terminal_tool
        import shlex
        import sys
        script = os.path.join(os.path.dirname(os.path.abspath(__file__)), "request_watcher.py")
        answer = json.loads(terminal_tool(shlex.join([sys.executable, script, "--result", path, "--id", request_id]),
                                          background=True, notify_on_complete=True, task_id=task_id, _host_local=True))
        return bool(isinstance(answer, dict) and answer.get("session_id"))
    except Exception as exc:
        logger.debug("mercury collab: no request watcher (%s: %s); the agent polls status instead", type(exc).__name__, exc)
        return False


def outcome_text(request_id, result):
    state = str(result.get("state") or "")
    reason = str(result.get("reason") or "").strip()
    if state == "done":
        return "Mercury request %s is done: the user approved it and Mercury made the change.%s" % (request_id, " " + reason if reason else "")
    if state == "declined":
        return "Mercury request %s was declined by the user.%s Do not retry it unless the user asks again." % (request_id, " Reason: " + reason if reason else "")
    if state == "failed":
        return "Mercury request %s was approved but failed: %s" % (request_id, reason or "no reason given")
    return "Mercury request %s is %s." % (request_id, state or "pending")


class Tool:
    """The ``collab_groups`` handler for one profile; ``peers_fn`` returns the machine's peer names or None when Hermes can't say."""

    def __init__(self, root_fn, profile_fn, peers_fn=None, watcher_fn=start_watcher, hostname_fn=identity.hostname):
        self._root, self._profile, self._hostname = root_fn, profile_fn, hostname_fn
        self._peers = peers_fn or (lambda: None)
        self._watcher = watcher_fn

    def available(self):
        return True

    def run(self, args, task_id=None, session_id=None, **_):
        args = args if isinstance(args, dict) else {}
        action = _text(args, "action").lower()
        if action == "list":
            return self._list()
        if action == "request":
            return self._request(args, task_id, session_id)
        if action == "status":
            return self._status(args)
        return _err("action must be one of: %s." % ", ".join(ACTIONS))

    # -- list --

    def _list(self):
        root = self._root()
        name, source = identity.my_name(root, self._hostname)
        rows = []
        for g in read_groups(root):
            mine = identity.my_members(g, self._profile(), root, self._hostname)
            rows.append({"name": g["name"], "id": g["id"], "goal": g["goal"], "repo": g["repo"], "home": g["home"],
                         "board": g["board"] or "none", "members": g["members"], "you": mine[0]["reach"] if mine else None,
                         "copy": copy_kind(g, root, self._hostname)})
        return json.dumps({"this_machine": {"name": name, "source": source}, "groups": rows})

    # -- request --

    def _folder(self):
        return os.path.join(str(self._root()), "mercury", "requests")

    def _request(self, args, task_id, session_id):
        kind = _text(args, "kind").lower()
        if kind not in KINDS:
            return _err("kind must be one of: %s." % ", ".join(KINDS))
        groups = read_groups(self._root())
        problem, group_name, group_id, verified, request_args = self._check(kind, args, groups)
        if problem:
            return _err(problem)
        request_id = "cr-" + secrets.token_hex(4)
        row = {"version": VERSION, "id": request_id, "kind": kind, "group": group_name, "group_id": group_id, "args": request_args,
               "verified": verified,
               "asker": {"profile": self._profile(), "session_id": session_id or "", "task_id": task_id or ""},
               "created_at": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime())}
        path = os.path.join(self._folder(), request_id + ".json")
        try:
            os.makedirs(self._folder(), exist_ok=True)
            with open(path + ".tmp", "w", encoding="utf-8") as f:
                json.dump(row, f)
            os.replace(path + ".tmp", path)
        except OSError as exc:
            return _err("Couldn't record the request: %s" % exc)
        watching = self._watcher(request_id, os.path.join(self._folder(), request_id + ".result.json"), task_id)
        message = WAIT_MESSAGE + (" This chat is woken with the answer when Mercury has one: tell the user it waits for their confirmation in Mercury, and finish your turn."
                                  if watching else " Tell the user it waits for their confirmation in Mercury; check collab_groups status with the request_id later.")
        return json.dumps({"message": message, "request_id": request_id, "kind": kind, "group": group_name})

    def _check(self, kind, args, groups):
        """``(problem, group name, group id, verified, stored args)``: a plain-words problem, or the request as it is stored."""
        if kind == "create_group":
            return self._check_create(args, groups)
        wanted = _text(args, "group")
        if not wanted:
            return "group is required: the name of the group (collab_groups list shows them).", None, None, False, None
        group = find_group(groups, wanted)
        if group is None and groups:
            return ("No group named '%s'. Groups: %s." % (wanted, ", ".join(g["name"] for g in groups))), None, None, False, None
        verified = group is not None
        name, group_id = (group["name"], group["id"]) if group else (wanted, "")
        if kind == "remove_member":
            return self._check_remove(args, group, name, group_id)
        machine = _text(args, "machine")
        if not machine:
            return "machine is required: the machine the member runs on.", None, None, False, None
        bad = self._machine_problem(machine, groups)
        if bad:
            return bad, None, None, False, None
        if kind == "add_member_existing":
            profile = _text(args, "profile")
            if not profile:
                return "profile is required: the agent that already exists on that machine.", None, None, False, None
            out = {"machine": machine, "profile": profile}
        else:
            out = {"machine": machine}
            profile = _text(args, "name")
            if profile and not rules.safe_profile(profile):
                return "name '%s' isn't a usable agent name: letters, digits, - and _, starting with a letter or digit." % profile, None, None, False, None
            for key in ("name", "clone_from", "instructions"):
                if _text(args, key):
                    out[key] = _text(args, key)
        if profile and group and any(_same_member(m, profile, machine) for m in group["members"]):
            return "%s on %s is already a member of %s." % (profile, machine, name), None, None, False, None
        if _clean_tags(args.get("tags")):
            out["tags"] = _clean_tags(args.get("tags"))
        return None, name, group_id, verified, out

    def _check_remove(self, args, group, name, group_id):
        member = _text(args, "member")
        if not member:
            return "member is required: the member's reach (or profile).", None, None, False, None
        if group is None:
            return None, name, group_id, False, {"member": member}
        want = member.casefold().lstrip("@")
        hits = [m for m in group["members"] if want in (m["profile"].casefold(), m["reach"].casefold())]
        if not hits:
            return ("'%s' is not a member of %s. Members: %s." % (member, name, ", ".join(m["reach"] for m in group["members"]) or "none")), None, None, False, None
        if len(hits) > 1:
            return "'%s' names several members of %s; use their reach value." % (member, name), None, None, False, None
        if len(group["members"]) == 1:
            return "%s is the last member of %s, and a group needs one." % (hits[0]["reach"], name), None, None, False, None
        m = hits[0]
        return None, name, group_id, True, {"member": m["reach"], "profile": m["profile"], "machine": m["machine"]}

    def _check_create(self, args, groups):
        name = _text(args, "name")
        if not name:
            return "name is required: what to call the new group.", None, None, False, None
        if find_group(groups, name) is not None:
            return "A group named '%s' already exists." % name, None, None, False, None
        out = {k: _text(args, k) for k in ("goal", "repo") if _text(args, k)}
        members = args.get("members")
        if members:
            if not isinstance(members, list):
                return "members must be a list of {machine, name?, clone_from?, profile?, tags?}.", None, None, False, None
            kept = []
            for i, m in enumerate(members):
                m = m if isinstance(m, dict) else {}
                label = str(m.get("name") or m.get("profile") or "member %d" % (i + 1))
                machine = str(m.get("machine") or "").strip()
                if not machine:
                    return "Member '%s' needs a machine." % label, None, None, False, None
                bad = self._machine_problem(machine, groups)
                if bad:
                    return bad, None, None, False, None
                row = {"machine": machine}
                for key in ("name", "clone_from", "profile"):
                    if str(m.get(key) or "").strip():
                        row[key] = str(m[key]).strip()
                if row.get("name") and not rules.safe_profile(row["name"]):
                    return "Member name '%s' isn't a usable agent name." % row["name"], None, None, False, None
                if _clean_tags(m.get("tags")):
                    row["tags"] = _clean_tags(m.get("tags"))
                kept.append(row)
            out["members"] = kept
        return None, name, "", bool(groups), out

    def _machine_problem(self, machine, groups):
        known = _machines(groups, self._peers())
        if not known or machine.casefold() in known:
            return None
        return "Mercury doesn't know a machine called '%s'. Machines: %s." % (machine, ", ".join(sorted(known.values(), key=str.casefold)))

    # -- status --

    def _read_request(self, request_id):
        if not _REQUEST_ID.match(request_id or ""):
            return None
        row = rules._meta(os.path.join(self._folder(), request_id + ".json"))
        if not row or (row.get("asker") or {}).get("profile") != self._profile():
            return None
        return row

    def _state(self, request_id):
        result = rules._meta(os.path.join(self._folder(), request_id + ".result.json"))
        state = str(result.get("state") or "")
        return (state if state in STATES else "pending"), (result.get("reason") if state in STATES else None)

    def _status(self, args):
        request_id = _text(args, "request_id")
        if request_id:
            row = self._read_request(request_id)
            if row is None:
                return _err("No request %s from you." % request_id)
            state, reason = self._state(request_id)
            answer = {"request_id": request_id, "kind": row.get("kind"), "group": row.get("group"), "state": state}
            if reason:
                answer["reason"] = reason
            return json.dumps(answer)
        try:
            names = sorted(n[:-5] for n in os.listdir(self._folder()) if n.startswith("cr-") and n.endswith(".json") and not n.endswith(".result.json"))
        except OSError:
            names = []
        rows = []
        for name in names:
            row = self._read_request(name)
            if row is not None:
                state, reason = self._state(name)
                rows.append({"request_id": name, "kind": row.get("kind"), "group": row.get("group"), "state": state, **({"reason": reason} if reason else {})})
        return json.dumps({"requests": rows[-20:]})


def peers_from_hermes(root_fn):
    """A callable returning the machine's peer names, or None when Hermes's roster helpers aren't importable."""
    def read():
        try:
            from pathlib import Path
            from bots.roster_probe import _peers
            return list(_peers(Path(str(root_fn()))))
        except Exception as exc:
            logger.debug("mercury collab: Hermes's peer roster unavailable (%s: %s)", type(exc).__name__, exc)
            return None
    return read
