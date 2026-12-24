"""Group rules for the session's profile, read from the group store Mercury keeps on this machine.

Mercury renders each member's rules (C# stays the single source of the text) and writes them to
``<root home>/mercury/groups/<id>/members/<profile>.md``, with ``<profile>.json`` beside it naming the group and its board.
This module only reads those files and packs them into the plugin's prompt sections. Layout: docs/mercury-plugin.md.
"""

import json
import os
import re

# Hermes renders sections in id order, skips one longer than its max_chars, and caps all plugin sections at 8000
# characters with framing; collab.py's always-on section takes up to 1400 of them, so the rules keep 6000 and the frames fit.
SECTION_IDS = ("mercury.group-rules", "mercury.group-rules-2")
MAX_CHARS = 4000
TOTAL_CHARS = 6000

LEAD = "Rules of the collaboration groups you belong to (kept by Mercury). Each applies to your work in that group."
CUT_NOTE = "[Rules cut here: longer than the Mercury plugin can serve. Ask the user to shorten them.]"
NO_ROOM = "Not shown (no room left in your instructions): "

_STORE_ID = re.compile(r"^[a-z0-9][a-z0-9-]{0,63}$")
_PROFILE = re.compile(r"^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$")
_GROUP_LINE = re.compile(r"^group:\s*(.+?)\s*$")


def root_of(home):
    """The machine's root Hermes home from a profile home (``<root>/profiles/<name>`` or the root itself)."""
    home = os.path.normpath(str(home))
    parent = os.path.dirname(home)
    return os.path.dirname(parent) if os.path.basename(parent) == "profiles" else home


def profile_home(root, profile):
    """A profile's own home: the root for ``default``, else ``<root>/profiles/<name>``."""
    return root if profile == "default" else os.path.join(root, "profiles", profile)


def safe_profile(name):
    """The profile name when it is one Hermes could make (no path pieces), else None."""
    name = str(name or "").strip()
    return name if _PROFILE.match(name) else None


def _read(path):
    try:
        with open(path, "r", encoding="utf-8") as f:
            return f.read()
    except (OSError, UnicodeDecodeError):
        return None


def _meta(path):
    text = _read(path)
    if text is None:
        return {}
    try:
        data = json.loads(text)
    except ValueError:
        return {}
    return data if isinstance(data, dict) else {}


def _group_file_name(group_dir):
    """The ``group:`` key of the group file's front matter, or None."""
    text = _read(os.path.join(group_dir, "group.md")) or ""
    lines = text.replace("\r\n", "\n").split("\n")
    if not lines or lines[0].strip() != "---":
        return None
    for line in lines[1:]:
        if line.strip() == "---":
            break
        match = _GROUP_LINE.match(line)
        if match:
            value = match.group(1)
            if len(value) >= 2 and value[0] == value[-1] and value[0] in "\"'":
                value = value[1:-1]
            return value.strip() or None
    return None


def _member_file(members_dir, profile, suffix):
    """``<profile><suffix>`` in the folder, matched without regard to case (Mercury matches profiles that way)."""
    wanted = (profile + suffix).lower()
    try:
        names = os.listdir(members_dir)
    except OSError:
        return None
    exact = profile + suffix
    if exact in names:
        return os.path.join(members_dir, exact)
    found = next((n for n in sorted(names) if n.lower() == wanted), None)
    return os.path.join(members_dir, found) if found else None


def _by_agent_id(members_dir, wanted):
    """``(rules path, meta path)`` of the member whose details file names agent id ``wanted`` (a renamed profile, before Mercury
    rewrote its files under the new name), or ``(None, None)``."""
    if not wanted:
        return None, None
    try:
        names = sorted(os.listdir(members_dir))
    except OSError:
        return None, None
    for name in names:
        if not name.endswith(".json"):
            continue
        meta_path = os.path.join(members_dir, name)
        if str(_meta(meta_path).get("agent_id") or "").strip().lower() == wanted:
            rules_path = os.path.join(members_dir, name[:-len(".json")] + ".md")
            return (rules_path if os.path.exists(rules_path) else None), meta_path
    return None, None


def entries(root, profile, agent_id=None):
    """Every group this profile has a rules file in: ``[{id, name, rules, meta}]`` ordered by name. A group with no file under the
    profile's name serves the member file whose details carry the profile's ``agent_id`` (its permanent id: a renamed profile keeps
    its rules until Mercury rewrites them under the new name). Nothing when the profile name isn't a real one or the store doesn't
    exist."""
    profile = safe_profile(profile)
    if profile is None:
        return []
    groups_dir = os.path.join(str(root), "mercury", "groups")
    try:
        ids = sorted(os.listdir(groups_dir))
    except OSError:
        return []
    found = []
    for group_id in ids:
        if not _STORE_ID.match(group_id):
            continue
        group_dir = os.path.join(groups_dir, group_id)
        members_dir = os.path.join(group_dir, "members")
        rules_path = _member_file(members_dir, profile, ".md")
        meta_path = _member_file(members_dir, profile, ".json")
        if rules_path is None and meta_path is None:
            if agent_id is None:
                agent_id = _own_id(root, profile)
            rules_path, meta_path = _by_agent_id(members_dir, str(agent_id or "").strip().lower())
        meta = _meta(meta_path) if meta_path else {}
        text = (_read(rules_path) if rules_path else None) or ""
        name = str(meta.get("group") or "").strip() or _group_file_name(group_dir) or group_id
        found.append({"id": group_id, "name": name, "rules": text.replace("\r\n", "\n").strip(), "meta": meta})
    return sorted(found, key=lambda e: (e["name"].casefold(), e["id"]))


def _block(entry):
    return "### " + entry["name"] + "\n\n" + entry["rules"]


def soul_holds(root, profile, entry):
    """Whether the profile's SOUL.md still carries this group's block (the marker Mercury names in the details file): its
    rules are then served from there, and serving the file too would give the bot the rules twice."""
    marker = str(entry["meta"].get("soul_marker") or "")
    if not marker:
        return False
    profile = safe_profile(profile)
    if profile is None:
        return False
    return marker in (_read(os.path.join(profile_home(str(root), profile), "SOUL.md")) or "")


def pack(blocks):
    """Packs group blocks into the sections in order: each section holds whole blocks while they fit; a block too long
    for an empty section is cut with a note; blocks with no room left are named at the end of the last section."""
    sections = [[] for _ in SECTION_IDS]
    lengths = [len(LEAD) for _ in SECTION_IDS]
    left_out = []
    at = 0
    for name, block in blocks:
        while at < len(sections):
            budget = _budget(at, lengths)
            need = len(block) + 2
            if lengths[at] + need <= budget:
                sections[at].append(block)
                lengths[at] += need
                break
            if not sections[at]:
                room = budget - lengths[at] - 2 - len(CUT_NOTE) - 2
                if room > 0:
                    cut = block[:room].rstrip() + "\n\n" + CUT_NOTE
                    sections[at].append(cut)
                    lengths[at] += len(cut) + 2
                    at += 1
                    break
            at += 1
        else:
            left_out.append(name)
    texts = [LEAD + "\n\n" + "\n\n".join(s) if s else "" for s in sections]
    if left_out:
        note = NO_ROOM + ", ".join(left_out) + "."
        last = max((i for i, t in enumerate(texts) if t), default=0)
        if texts[last] and len(texts[last]) + 2 + len(note) <= _budget(last, lengths):
            texts[last] += "\n\n" + note
        elif not texts[last]:
            texts[last] = note
    return texts


def _budget(index, lengths):
    if index == 0:
        return MAX_CHARS
    used = sum(lengths[:index])
    return max(0, min(MAX_CHARS, TOTAL_CHARS - used))


def render(root, profile, agent_id=None):
    """The text of every section for the profile (empty strings for unused sections)."""
    blocks = [(e["name"], _block(e)) for e in entries(root, profile, agent_id) if e["rules"] and not soul_holds(root, profile, e)]
    return pack(blocks) if blocks else ["" for _ in SECTION_IDS]


def _own_id(root, profile):
    """The profile's permanent id from its own home (identity.agent_id; imported late, identity imports this module)."""
    from . import identity
    return identity.agent_id(root, profile)


def section_renderer(index, root_fn, profile_fn, on_render=None):
    """The callable Hermes calls once per new session for section ``index``: it reads the rules files of the session's
    profile (the plugin's own profile when the session doesn't say) and returns that section's share. ``on_render(session_id,
    profile)`` is told once per rendering (by the first section) what session was just given these rules."""

    def render_section(session_info):
        profile = str((session_info or {}).get("profile_name") or "").strip() or profile_fn()
        if index == 0 and on_render is not None:
            on_render(str((session_info or {}).get("session_id") or ""), profile)
        texts = render(root_fn(), profile)
        return texts[index] if 0 <= index < len(texts) else ""

    return render_section
