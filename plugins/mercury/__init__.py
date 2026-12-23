"""Mercury's Hermes plugin: collaboration-group rules for each new session, task-board tools, and agent_message.

Mercury (the desktop client) installs this folder into each profile's ``plugins/mercury`` on a machine and turns it on.
Rules come from the group store Mercury keeps on the machine (``rules.py``); the board tools talk to the group's Vikunja
board with the agent's own token (``board.py``); ``agent_message`` lets any chat message a group member through Hermes's
own delivery (``agent_message.py``). Standard library only. See docs/mercury-plugin.md in the Mercury repo.
"""

import logging
import os

from . import agent_message, board, rules

VERSION = "0.2.0"

logger = logging.getLogger(__name__)


def _hermes_home():
    try:
        from hermes_constants import get_hermes_home
        return str(get_hermes_home())
    except Exception:
        return os.environ.get("HERMES_HOME") or os.path.join(os.path.expanduser("~"), ".hermes")


def _root_home(home):
    try:
        from hermes_constants import get_default_hermes_root
        return str(get_default_hermes_root(home=home))
    except Exception:
        return rules.root_of(home)


def register(ctx, root=None, home=None):
    """Registers the rules sections and the board tools. ``root``/``home`` replace the machine's root home and this
    profile's home (tests); by default both are read once here, where Hermes runs register() inside the profile's home."""
    own_home = home or (lambda h=_hermes_home(): h)
    root_home = root or (lambda r=_root_home(own_home()): r)
    profile = str(getattr(ctx, "profile_name", "") or "default")

    for index, section_id in enumerate(rules.SECTION_IDS):
        ctx.register_system_prompt_section(section_id, rules.section_renderer(index, root_home, lambda: profile),
                                           position="after_memory", max_chars=rules.MAX_CHARS)

    tools = board.Tools(root_home, lambda: profile, own_home)
    for name, handler in (("board_cards", tools.cards), ("board_move", tools.move), ("board_comment", tools.comment)):
        ctx.register_tool(name=name, toolset=board.TOOLSET, schema=board.SCHEMAS[name], handler=handler,
                          check_fn=tools.available, description=board.SCHEMAS[name]["description"], emoji="\U0001F4CB")

    messenger = agent_message.Tool(root_home, lambda: profile)
    ctx.register_tool(name=agent_message.TOOL, toolset=agent_message.TOOLSET, schema=agent_message.SCHEMA,
                      handler=messenger.send, check_fn=messenger.available,
                      description=agent_message.SCHEMA["description"], emoji="\u2709\ufe0f")
    ctx.register_hook("pre_llm_call", agent_message.Keeper(messenger))
    logger.debug("mercury plugin %s registered for profile %s", VERSION, profile)
