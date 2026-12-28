"""Which member of a collab group this computer is.

A group file names each member's machine in Mercury's words (``machine:``). Hermes has no such name, so the plugin compares the
computer's hostname with it, ignoring case and any domain. A Hermes setting ``mercury.machine_name`` in the machine's root
``config.yaml`` replaces the hostname when it is not blank (Mercury writes it from Settings, for a machine whose hostname the
group doesn't use). The setting is read on every call, so a change needs no restart. Standard library only.
"""

import json
import os
import platform
import re

from . import rules

_TOP_KEY = re.compile(r"^([A-Za-z_][A-Za-z0-9_-]*)\s*:\s*(.*)$")
_NAME_LINE = re.compile(r"^\s+machine_name\s*:\s*(.*?)\s*$")


def hostname():
    """The computer's own name."""
    try:
        return str(platform.node() or "")
    except Exception:
        return ""


def _unquote(value):
    value = value.strip()
    if value[:1] in "\"'":
        end = value.find(value[0], 1)
        return value[1:end] if end > 0 else value[1:]
    return value.split(" #", 1)[0].strip()


def scan_machine_name(text):
    """``mercury.machine_name`` from a config file's text without a YAML library: the line inside the top-level ``mercury:``
    block. Empty when absent or blank."""
    inside = False
    for line in (text or "").replace("\r\n", "\n").split("\n"):
        if not line.strip() or line.lstrip().startswith("#"):
            continue
        if not line[0].isspace():
            match = _TOP_KEY.match(line)
            inside = bool(match) and match.group(1) == "mercury"
            continue
        if inside:
            match = _NAME_LINE.match(line)
            if match:
                return _unquote(match.group(1))
    return ""


def configured_name(root):
    """The ``mercury.machine_name`` setting of the machine's root config, or an empty string."""
    text = rules._read(os.path.join(str(root), "config.yaml"))
    if text is None:
        return ""
    try:
        import yaml
        data = yaml.safe_load(text)
        block = data.get("mercury") if isinstance(data, dict) else None
        name = block.get("machine_name") if isinstance(block, dict) else None
        return str(name).strip() if name is not None else ""
    except Exception:
        return scan_machine_name(text)


def my_name(root, hostname_fn=hostname):
    """``(name, source)``: the setting when set (source ``setting``), else the hostname (source ``hostname``)."""
    setting = configured_name(root)
    if setting:
        return setting, "setting"
    return str(hostname_fn() or "").strip(), "hostname"


def _short(name):
    return str(name or "").strip().split(".", 1)[0].casefold()


def same_machine(a, b):
    """Whether two machine names are one machine: case and domain don't count; a blank name is no machine."""
    return bool(_short(a)) and _short(a) == _short(b)


def is_this_machine(machine, root, hostname_fn=hostname):
    return same_machine(machine, my_name(root, hostname_fn)[0])


def agent_id(root, profile):
    """This agent's permanent id: ``<profile home>/mercury/agent-id.json`` (``{"id": ...}``), which Mercury writes and which moves
    with the home when the profile is renamed. Empty when the file is missing or holds no id."""
    name = rules.safe_profile(profile)
    if name is None:
        return ""
    text = rules._read(os.path.join(rules.profile_home(str(root), name), "mercury", "agent-id.json"))
    try:
        value = json.loads(text).get("id") if text else ""
    except (ValueError, AttributeError):
        return ""
    value = str(value or "").strip().lower()
    return value if value and all(c.isalnum() or c == "-" for c in value) and len(value) <= 64 else ""


def my_members(group, profile, root, hostname_fn=hostname):
    """The members of ``group`` (a parsed group) that are this agent. A member carrying an ``agent_id`` is this agent when its id is
    this profile's own (so a renamed profile is still found before Mercury updates the group); otherwise it is this profile on this
    computer, a member without a ``machine`` using the machine part of its ``reach``."""
    mine_id = agent_id(root, profile)
    mine = []
    for m in group.get("members") or []:
        member_id = str(m.get("agent_id") or "").strip().lower()
        if mine_id and member_id:
            if member_id == mine_id:
                mine.append(m)
            continue
        machine = m.get("machine") or str(m.get("reach") or "").partition("/")[0]
        if str(m.get("profile") or "").casefold() == str(profile or "").casefold() and is_this_machine(machine, root, hostname_fn):
            mine.append(m)
    return mine
