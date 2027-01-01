"""What register(ctx) hands Hermes: two bounded prompt sections and three board tools in one toolset."""

import json
import unittest

from .support import Store

import mercury


class FakeContext:
    profile_name = "scribe"

    def __init__(self):
        self.sections = []
        self.tools = []
        self.hooks = []

    def register_hook(self, hook_name, callback, *, hold_stream=False):
        self.hooks.append((hook_name, callback))

    def register_system_prompt_section(self, id, content, *, position="after_memory", max_chars=4000):
        self.sections.append((id, content, position, max_chars))

    def register_tool(self, name, toolset, schema, handler, check_fn=None, requires_env=None, is_async=False,
                      description="", emoji="", override=False, default_platforms=()):
        self.tools.append({"name": name, "toolset": toolset, "schema": schema, "handler": handler, "check_fn": check_fn,
                           "override": override, "description": description})


class RegisterTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.ctx = FakeContext()
        mercury.register(self.ctx, root=lambda: self.store.root, home=lambda: self.store.root)

    def tearDown(self):
        self.store.close()

    def test_given_the_plugin_when_registered_then_it_adds_the_always_on_section_and_two_rules_sections_within_hermes_limits(self):
        # Given / When: setUp registered it
        # Then
        ids = [s[0] for s in self.ctx.sections]
        self.assertEqual(ids, ["mercury.group-rules", "mercury.group-rules-2", "mercury.collab-groups"])
        self.assertTrue(all(callable(s[1]) and s[2] == "after_memory" and 0 < s[3] <= 4000 for s in self.ctx.sections))

    def test_given_the_three_sections_at_their_limits_when_framed_then_they_fit_hermes_aggregate_budget_of_8000_characters(self):
        # Given: the rules never exceed TOTAL_CHARS together, the awareness section never exceeds its max
        from mercury import collab, rules
        # When
        worst = rules.TOTAL_CHARS + collab.MAX_CHARS
        # Then: three frames (heading, length comment, separators) cost under 300 and the container about 60
        self.assertLessEqual(worst + 3 * 100 + 60, 8000)

    def test_given_an_agent_in_no_group_when_the_always_on_section_renders_then_it_still_tells_it_about_collab_groups(self):
        # Given
        self.store.group_md("studio-1a2b3c", "---\ngroup: Studio\nmembers:\n  - name: Other\n    profile: other\n    machine: Tower\n    reach: tower/other\n---\n")
        section = next(s for s in self.ctx.sections if s[0] == "mercury.collab-groups")
        # When
        text = section[1]({"profile_name": "stranger"})
        # Then
        self.assertIn("collab_groups", text)
        self.assertIn("Studio", text)

    def test_given_the_plugin_when_registered_then_the_board_tools_and_agent_message_share_its_toolset_and_override_nothing(self):
        # Given / When: setUp registered it
        # Then
        self.assertEqual([t["name"] for t in self.ctx.tools], ["board_cards", "board_move", "board_comment", "agent_message", "collab_groups"])
        self.assertTrue(all(t["toolset"] == "mercury" and not t["override"] and callable(t["check_fn"]) for t in self.ctx.tools))

    def test_given_each_tool_schema_when_read_then_its_name_matches_and_required_fields_are_declared(self):
        # Given / When
        schemas = {t["name"]: t["schema"] for t in self.ctx.tools}
        # Then
        for name, schema in schemas.items():
            self.assertEqual(schema["name"], name)
            self.assertEqual(schema["parameters"]["type"], "object")
        self.assertEqual(schemas["board_move"]["parameters"]["required"], ["card_id", "column"])
        self.assertEqual(schemas["board_comment"]["parameters"]["required"], ["card_id", "text"])
        self.assertEqual(schemas["agent_message"]["parameters"]["required"], ["target", "message"])
        self.assertEqual(schemas["collab_groups"]["parameters"]["required"], ["action"])

    def test_given_an_agent_with_no_group_when_the_collab_tool_is_checked_then_it_is_still_available(self):
        # Given / When
        tool = next(t for t in self.ctx.tools if t["name"] == "collab_groups")
        # Then
        self.assertTrue(tool["check_fn"]())

    def test_given_the_plugin_when_registered_then_agent_message_watches_wake_turns_through_pre_llm_call(self):
        # Given / When: setUp registered it
        # Then
        self.assertEqual({h[0] for h in self.ctx.hooks}, {"pre_llm_call", "post_tool_call", "pre_tool_call"})
        self.assertTrue(all(callable(h[1]) for h in self.ctx.hooks))

    def test_given_the_plugin_when_registered_then_message_agent_calls_pass_the_reply_to_hook(self):
        # Given / When: setUp registered it
        from mercury import agent_message
        # Then
        self.assertEqual([type(h[1]) for h in self.ctx.hooks if h[0] == "pre_tool_call"], [agent_message.ReplyTo])

    def test_given_the_plugin_when_registered_then_card_claims_watch_every_tool_call_and_notes_reach_the_next_turn(self):
        # Given / When: setUp registered it
        from mercury import claims
        # Then
        self.assertEqual([type(h[1]) for h in self.ctx.hooks if h[0] == "post_tool_call"], [claims.Recorder])
        self.assertIn(claims.Notes, [type(h[1]) for h in self.ctx.hooks if h[0] == "pre_llm_call"])

    def test_given_the_manifest_when_read_then_it_declares_every_hook_it_registers(self):
        # Given
        import os
        with open(os.path.join(os.path.dirname(mercury.__file__), "plugin.yaml"), encoding="utf-8") as f:
            manifest = f.read()
        # When
        hooks = manifest.split("provides_hooks:", 1)[1]
        # Then
        self.assertIn("  - pre_llm_call", hooks)
        self.assertIn("  - post_tool_call", hooks)
        self.assertIn("  - pre_tool_call", hooks)

    def test_given_a_rules_file_for_the_plugin_profile_when_a_section_renders_then_it_holds_the_rules(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio")
        # When
        text = self.ctx.sections[0][1]({"profile_name": ""})
        # Then
        self.assertIn("Be kind.", text)

    def test_given_no_board_group_when_a_tool_is_called_anyway_then_it_answers_json_with_an_error(self):
        # Given
        handler = self.ctx.tools[0]["handler"]
        # When
        answer = json.loads(handler({}, task_id="t"))
        # Then
        self.assertIn("error", answer)

    def test_given_the_manifest_when_read_then_its_version_matches_the_module_version(self):
        # Given
        import os
        with open(os.path.join(os.path.dirname(mercury.__file__), "plugin.yaml"), encoding="utf-8") as f:
            manifest = f.read()
        # When / Then
        self.assertIn('version: "%s"' % mercury.VERSION, manifest)


class KeeperRegisterTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def test_given_register_when_it_runs_then_it_hands_the_machine_root_to_the_serve_keeper(self):
        # Given
        calls = []
        # When
        mercury.register(FakeContext(), root=lambda: self.store.root, home=lambda: self.store.root, start_keeper=calls.append)
        # Then
        self.assertEqual([self.store.root], calls)

    def test_given_the_keeper_fails_to_start_when_register_runs_then_the_plugin_still_registers(self):
        # Given
        def boom(root):
            raise RuntimeError("no threads")
        ctx = FakeContext()
        # When
        mercury.register(ctx, root=lambda: self.store.root, home=lambda: self.store.root, start_keeper=boom)
        # Then
        self.assertTrue(ctx.tools)

    def test_given_a_test_process_when_register_runs_with_the_real_starter_then_no_keeper_thread_starts(self):
        # Given
        import threading
        before = {t.name for t in threading.enumerate()}
        # When
        mercury.register(FakeContext(), root=lambda: self.store.root, home=lambda: self.store.root)
        # Then
        self.assertNotIn("mercury-serve-keeper", {t.name for t in threading.enumerate()} - before)


if __name__ == "__main__":
    unittest.main()
