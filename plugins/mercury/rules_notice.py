"""A one-time note when a collab member's rules change after a session started.

Hermes renders a session's system prompt once, so a long-running chat (a Bot Chat above all) keeps the rules it began with. When the
rules prompt sections render for a session they are recorded here; on each turn the ``pre_llm_call`` hook compares what the session
was given with the rules now. On the turn after a change it adds a short note (the changed groups' current text, never the system
prompt, so the cached prompt stays as it was), then records the new state, so each revision is announced once per session. A session
this plugin never saw start takes the current rules as its baseline and is told only about later changes.
"""

import hashlib
import json
import os
import time

from . import rules

SEEN_DAYS = 30
SEEN_MAX = 300
NOTE_CHARS = 1800

LEAD = ("[Mercury] Your collaboration-group rules changed after this chat started (%s). Follow the current text below; it replaces what "
        "your instructions say for those groups.")
CUT = "\n[Cut here: start a new chat to get the rules in full.]"


def _hash(text):
    return hashlib.sha1(text.encode("utf-8")).hexdigest()


class Notice:
    """Records what each session was given and adds the note on the turn after a change. ``root_fn``/``profile_fn`` name the machine's
    root home and this plugin copy's profile."""

    def __init__(self, root_fn, profile_fn, now=time.time):
        self._root, self._profile, self._now = root_fn, profile_fn, now

    def _path(self, profile):
        return os.path.join(str(self._root()), "mercury", "rules-seen", profile + ".json")

    def _groups(self, profile):
        """``{group id: (name, rules text)}`` for the groups whose rules this profile is served: what the sections render."""
        root = self._root()
        return {e["id"]: (e["name"], e["rules"]) for e in rules.entries(root, profile) if e["rules"] and not rules.soul_holds(root, profile, e)}

    def _load(self, path):
        try:
            with open(path, "r", encoding="utf-8") as f:
                data = json.load(f)
        except (OSError, ValueError):
            return {}
        return data if isinstance(data, dict) else {}

    def _save(self, path, seen):
        cutoff = self._now() - SEEN_DAYS * 86400
        live = {k: v for k, v in seen.items() if isinstance(v, dict) and (v.get("at") or 0) >= cutoff}
        newest = sorted(live.items(), key=lambda kv: kv[1].get("at") or 0)[-SEEN_MAX:]
        try:
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path + ".tmp", "w", encoding="utf-8") as f:
                json.dump(dict(newest), f)
            os.replace(path + ".tmp", path)
        except OSError:
            pass

    def _remember(self, session_id, profile, groups):
        path = self._path(profile)
        seen = self._load(path)
        seen[session_id] = {"at": self._now(), "groups": {gid: [name, _hash(text)] for gid, (name, text) in groups.items()}}
        self._save(path, seen)

    def record(self, session_id, profile):
        """The rules sections just rendered for ``session_id``: this is what it was given."""
        profile = rules.safe_profile(profile)
        if not session_id or profile is None:
            return
        try:
            self._remember(str(session_id), profile, self._groups(profile))
        except Exception:
            pass

    def __call__(self, session_id=None, **_):
        """The ``pre_llm_call`` hook: ``{"context": note}`` on the turn after the rules changed, else None."""
        profile = rules.safe_profile(self._profile())
        if not session_id or profile is None:
            return None
        try:
            groups = self._groups(profile)
            path = self._path(profile)
            before = self._load(path).get(str(session_id))
            if not isinstance(before, dict):
                self._remember(str(session_id), profile, groups)
                return None
            old = {gid: tuple(v) for gid, v in (before.get("groups") or {}).items() if isinstance(v, list) and len(v) == 2}
            new = {gid: (name, _hash(text)) for gid, (name, text) in groups.items()}
            if old == new:
                return None
            self._remember(str(session_id), profile, groups)
            return {"context": self._note(old, new, groups)}
        except Exception:
            return None

    @staticmethod
    def _note(old, new, groups):
        changed = [gid for gid in sorted(new, key=lambda g: (new[g][0].casefold(), g)) if old.get(gid) != new[gid]]
        gone = [old[gid][0] for gid in sorted(old, key=lambda g: (old[g][0].casefold(), g)) if gid not in new]
        names = [groups[gid][0] for gid in changed] + gone
        parts = ["### %s\n\n%s" % groups[gid] for gid in changed] + ["- %s: no longer applies." % name for name in gone]
        text = LEAD % ", ".join(names) + "\n\n" + "\n\n".join(parts)
        return text if len(text) <= NOTE_CHARS else text[:NOTE_CHARS].rstrip() + CUT
