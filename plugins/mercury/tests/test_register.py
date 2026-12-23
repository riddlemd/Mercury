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

    def test_given_the_plugin_when_registered_then_it_adds_two_sections_within_hermes_limits(self):
        # Given / When: setUp registered it
        # Then
        ids = [s[0] for s in self.ctx.sections]
        self.assertEqual(ids, ["mercury.group-rules", "mercury.group-rules-2"])
        self.assertTrue(all(callable(s[1]) and s[2] == "after_memory" and 0 < s[3] <= 4000 for s in self.ctx.sections))

    def test_given_the_plugin_when_registered_then_the_board_tools_and_agent_message_share_its_toolset_and_override_nothing(self):
        # Given / When: setUp registered it
        # Then
        self.assertEqual([t["name"] for t in self.ctx.tools], ["board_cards", "board_move", "board_comment", "agent_message"])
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

    def test_given_the_plugin_when_registered_then_agent_message_watches_wake_turns_through_pre_llm_call(self):
        # Given / When: setUp registered it
        # Then
        self.assertEqual([h[0] for h in self.ctx.hooks], ["pre_llm_call"])
        self.assertTrue(callable(self.ctx.hooks[0][1]))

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


if __name__ == "__main__":
    unittest.main()
