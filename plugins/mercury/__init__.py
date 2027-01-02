"""Mercury's Hermes plugin: collaboration-group rules for each new session (and a one-time note when they change under a running
chat), task-board tools, agent_message, and the ``collab_groups`` tool with the section that tells every agent what collab groups are.

Mercury (the desktop client) installs this folder into each profile's ``plugins/mercury`` on a machine and turns it on.
Rules come from the group store Mercury keeps on the machine (``rules.py``); the board tools talk to the group's Vikunja
board with the agent's own token (``board.py``); ``agent_message`` lets any chat message a group member through Hermes's
own delivery (``agent_message.py``). ``identity.py`` says which collab member this machine is. ``claims.py`` records which chat works on
which board card, for the board check. ``serve_keeper.py`` keeps ``hermes serve`` running when Mercury asks it to; ``serve_refresh.py`` restarts one an update left on old code. Standard library only. See docs/mercury-plugin.md in the Mercury repo.
"""

import logging
import os

from . import agent_message, board, claims, collab, rules, rules_notice, serve_keeper, serve_refresh

VERSION = "0.7.3"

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


def register(ctx, root=None, home=None, start_keeper=None):
    """Registers the rules sections and the board tools. ``root``/``home`` replace the machine's root home and this
    profile's home (tests); by default both are read once here, where Hermes runs register() inside the profile's home.
    ``start_keeper`` replaces the serve keeper's starter (tests)."""
    own_home = home or (lambda h=_hermes_home(): h)
    root_home = root or (lambda r=_root_home(own_home()): r)
    profile = str(getattr(ctx, "profile_name", "") or "default")

    notice = rules_notice.Notice(root_home, lambda: profile)
    for index, section_id in enumerate(rules.SECTION_IDS):
        ctx.register_system_prompt_section(section_id, rules.section_renderer(index, root_home, lambda: profile, on_render=notice.record),
                                           position="after_memory", max_chars=rules.MAX_CHARS)

    # The always-on section is not gated on a group: every agent should know collab groups exist, members or not.
    ctx.register_system_prompt_section(collab.SECTION_ID, collab.section_renderer(root_home), position="after_memory",
                                       max_chars=collab.MAX_CHARS)

    tools = board.Tools(root_home, lambda: profile, own_home)
    for name, handler in (("board_cards", tools.cards), ("board_move", tools.move), ("board_comment", tools.comment)):
        ctx.register_tool(name=name, toolset=board.TOOLSET, schema=board.SCHEMAS[name], handler=handler,
                          check_fn=tools.available, description=board.SCHEMAS[name]["description"], emoji="\U0001F4CB")

    messenger = agent_message.Tool(root_home, lambda: profile)
    ctx.register_tool(name=agent_message.TOOL, toolset=agent_message.TOOLSET, schema=agent_message.SCHEMA,
                      handler=messenger.send, check_fn=messenger.available,
                      description=agent_message.SCHEMA["description"], emoji="\u2709\ufe0f")
    ctx.register_hook("pre_llm_call", agent_message.Keeper(messenger))
    # A session keeps the rules it started with; this says so on the turn after they change (docs/mercury-plugin.md).
    ctx.register_hook("pre_llm_call", notice)
    # Hermes's message_agent names no sender machine across peers; this adds the reply address for group members there.
    ctx.register_hook("pre_tool_call", agent_message.ReplyTo(root_home, lambda: profile))

    # Card claims: which chat works on which board card, so the board check never hands it to a second chat (claims.py).
    ctx.register_hook("post_tool_call", claims.Recorder(own_home, tools.boards))
    ctx.register_hook("pre_llm_call", claims.Notes(own_home))

    collab_tool = collab.Tool(root_home, lambda: profile, peers_fn=collab.peers_from_hermes(root_home))
    ctx.register_tool(name=collab.TOOL, toolset=collab.TOOLSET, schema=collab.SCHEMA, handler=collab_tool.run,
                      check_fn=collab_tool.available, description=collab.SCHEMA["description"], emoji="\U0001F465")

    # The keeper acts only inside the gateway process and only while mercury/serve.json asks for it (serve_keeper.py).
    try:
        (start_keeper or serve_keeper.start)(root_home())
    except Exception:
        logger.exception("mercury plugin: the serve keeper didn't start")
    # A serve/dashboard an update left on old code is restarted from the default gateway (serve_refresh.py); tests pass
    # root/home and never start it.
    if root is None and home is None:
        try:
            if serve_refresh.should_watch(own_home(), root_home()):
                serve_refresh.start(root_home())
        except Exception as exc:
            logger.debug("mercury serve refresh not started: %s", exc)
    logger.debug("mercury plugin %s registered for profile %s", VERSION, profile)
