"""The one-time "your collab rules changed" note: a session keeps the rules it started with, so the turn after a change says what changed."""

import json
import os
import unittest

from .support import Store

import mercury
from mercury import rules, rules_notice


class FakeContext:
    profile_name = "scribe"

    def __init__(self):
        self.sections, self.hooks = [], []

    def register_hook(self, hook_name, callback, *, hold_stream=False):
        self.hooks.append((hook_name, callback))

    def register_system_prompt_section(self, id, content, *, position="after_memory", max_chars=4000):
        self.sections.append((id, content))

    def register_tool(self, **kwargs):
        pass


class NoteTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio")
        self.notice = rules_notice.Notice(lambda: self.store.root, lambda: "scribe", now=lambda: 1000.0)

    def tearDown(self):
        self.store.close()

    def start(self, session="s1"):
        self.notice.record(session, "scribe")

    def change(self, text, group="studio-1a2b3c", profile="scribe", name="Studio"):
        self.store.add(group, profile, rules=text, name=name)

    def test_given_a_session_started_with_the_current_rules_when_a_turn_runs_then_there_is_no_note(self):
        # Given
        self.start()
        # When / Then
        self.assertIsNone(self.notice(session_id="s1"))

    def test_given_rules_changed_after_the_session_started_when_a_turn_runs_then_it_gets_one_note_with_the_new_text(self):
        # Given
        self.start()
        self.change("Be kind. And be brief.")
        # When
        first = self.notice(session_id="s1")
        # Then
        self.assertEqual(list(first), ["context"])
        self.assertIn("Studio", first["context"])
        self.assertIn("Be kind. And be brief.", first["context"])
        self.assertIn("changed", first["context"])

    def test_given_a_note_was_given_when_the_next_turns_run_then_nothing_more_is_added_until_the_rules_change_again(self):
        # Given
        self.start()
        self.change("Version two.")
        self.assertIsNotNone(self.notice(session_id="s1"))
        # When / Then: quiet turns keep the prompt cache; a further change gets its own note
        self.assertIsNone(self.notice(session_id="s1"))
        self.assertIsNone(self.notice(session_id="s1"))
        self.change("Version three.")
        self.assertIn("Version three.", self.notice(session_id="s1")["context"])
        self.assertIsNone(self.notice(session_id="s1"))

    def test_given_two_sessions_when_the_rules_change_then_each_is_told_once(self):
        # Given
        self.start("s1")
        self.start("s2")
        self.change("Version two.")
        # When / Then
        self.assertIsNotNone(self.notice(session_id="s1"))
        self.assertIsNotNone(self.notice(session_id="s2"))
        self.assertIsNone(self.notice(session_id="s1"))
        self.assertIsNone(self.notice(session_id="s2"))

    def test_given_a_session_the_plugin_never_saw_start_when_a_turn_runs_then_the_current_rules_are_its_baseline_and_a_later_change_is_noted(self):
        # Given: an older Bot Chat that began before the plugin kept records
        # When
        self.assertIsNone(self.notice(session_id="old"))
        self.change("Version two.")
        # Then
        self.assertIn("Version two.", self.notice(session_id="old")["context"])

    def test_given_a_turn_with_no_session_id_when_it_runs_then_there_is_no_note_and_nothing_is_recorded(self):
        # Given / When
        answer = self.notice(session_id=None)
        # Then
        self.assertIsNone(answer)
        self.assertFalse(os.path.exists(os.path.join(self.store.root, "mercury", "rules-seen")))

    def test_given_a_change_to_another_profiles_rules_when_a_turn_runs_then_there_is_no_note(self):
        # Given
        self.start()
        self.store.add("studio-1a2b3c", "other", rules="Other's rules.", name="Studio")
        # When / Then
        self.assertIsNone(self.notice(session_id="s1"))

    def test_given_a_group_removed_when_a_turn_runs_then_the_note_says_it_no_longer_applies(self):
        # Given
        self.store.add("garden-9f8e7d", "scribe", rules="Water daily.", name="Garden")
        self.start()
        os.remove(os.path.join(self.store.group_dir("garden-9f8e7d"), "members", "scribe.md"))
        # When
        note = self.notice(session_id="s1")["context"]
        # Then
        self.assertIn("Garden", note)
        self.assertIn("no longer applies", note)
        self.assertNotIn("Water daily.", note)

    def test_given_a_group_added_when_a_turn_runs_then_the_note_carries_its_rules(self):
        # Given
        self.start()
        self.store.add("garden-9f8e7d", "scribe", rules="Water daily.", name="Garden")
        # When
        note = self.notice(session_id="s1")["context"]
        # Then
        self.assertIn("Water daily.", note)
        self.assertNotIn("Be kind.", note)

    def test_given_only_the_changed_group_when_noted_then_unchanged_groups_are_left_out(self):
        # Given
        self.store.add("garden-9f8e7d", "scribe", rules="Water daily.", name="Garden")
        self.start()
        self.change("Be kind. Again.")
        # When
        note = self.notice(session_id="s1")["context"]
        # Then
        self.assertIn("Be kind. Again.", note)
        self.assertNotIn("Water daily.", note)

    def test_given_very_long_rules_when_noted_then_the_note_is_cut_and_points_to_a_new_chat(self):
        # Given
        self.start()
        self.change("word " * 2000)
        # When
        note = self.notice(session_id="s1")["context"]
        # Then
        self.assertLessEqual(len(note), rules_notice.NOTE_CHARS + 200)
        self.assertIn("new chat", note)

    def test_given_a_group_whose_rules_sit_in_soul_when_the_snapshot_is_taken_then_it_is_left_out_as_the_renderer_leaves_it_out(self):
        # Given
        self.store.add("garden-9f8e7d", "scribe", rules="Water daily.", name="Garden", marker="<!-- collab-group:garden -->")
        self.store.soul("scribe", "x <!-- collab-group:garden --> y")
        self.start()
        # When: its file changes while SOUL.md still serves it
        self.store.add("garden-9f8e7d", "scribe", rules="Water twice.", name="Garden", marker="<!-- collab-group:garden -->")
        # Then
        self.assertIsNone(self.notice(session_id="s1"))

    def test_given_many_sessions_when_recorded_then_only_the_newest_are_kept(self):
        # Given
        clock = [1000.0]
        notice = rules_notice.Notice(lambda: self.store.root, lambda: "scribe", now=lambda: clock[0])
        # When
        for i in range(rules_notice.SEEN_MAX + 25):
            clock[0] += 1
            notice.record("s%d" % i, "scribe")
        # Then
        path = os.path.join(self.store.root, "mercury", "rules-seen", "scribe.json")
        with open(path, encoding="utf-8") as f:
            kept = json.load(f)
        self.assertEqual(len(kept), rules_notice.SEEN_MAX)
        self.assertIn("s%d" % (rules_notice.SEEN_MAX + 24), kept)
        self.assertNotIn("s0", kept)

    def test_given_sessions_older_than_the_window_when_recorded_then_they_are_dropped(self):
        # Given
        clock = [1000.0]
        notice = rules_notice.Notice(lambda: self.store.root, lambda: "scribe", now=lambda: clock[0])
        notice.record("ancient", "scribe")
        # When
        clock[0] += rules_notice.SEEN_DAYS * 86400 + 5
        notice.record("fresh", "scribe")
        # Then
        with open(os.path.join(self.store.root, "mercury", "rules-seen", "scribe.json"), encoding="utf-8") as f:
            kept = json.load(f)
        self.assertEqual(list(kept), ["fresh"])

    def test_given_an_unreadable_record_file_when_a_turn_runs_then_it_is_treated_as_empty_and_never_raises(self):
        # Given
        folder = os.path.join(self.store.root, "mercury", "rules-seen")
        os.makedirs(folder)
        with open(os.path.join(folder, "scribe.json"), "w", encoding="utf-8") as f:
            f.write("{broken")
        # When / Then
        self.assertIsNone(self.notice(session_id="s1"))

    def test_given_a_record_folder_that_cannot_be_written_when_a_turn_runs_then_it_never_raises(self):
        # Given: a file where the folder must go
        os.makedirs(os.path.join(self.store.root, "mercury"), exist_ok=True)
        with open(os.path.join(self.store.root, "mercury", "rules-seen"), "w", encoding="utf-8") as f:
            f.write("x")
        # When / Then
        self.assertIsNone(self.notice(session_id="s1"))
        self.notice.record("s1", "scribe")


class RegisteredTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio")
        self.ctx = FakeContext()
        mercury.register(self.ctx, root=lambda: self.store.root, home=lambda: self.store.root)

    def tearDown(self):
        self.store.close()

    def test_given_the_plugin_when_registered_then_a_second_pre_llm_call_hook_carries_the_note(self):
        # Given / When: setUp registered it
        # Then
        self.assertEqual([h[0] for h in self.ctx.hooks][:2], ["pre_llm_call", "pre_llm_call"])
        self.assertIsInstance(self.ctx.hooks[1][1], rules_notice.Notice)

    def test_given_a_session_that_rendered_its_rules_when_they_change_then_the_next_turn_through_the_hook_gets_the_note_once(self):
        # Given: the session's first prompt build renders the rules sections (that records what it was given)
        info = {"session_id": "s1", "profile_name": "scribe"}
        for _id, content in self.ctx.sections:
            content(info)
        hook = self.ctx.hooks[1][1]
        self.assertIsNone(hook(session_id="s1", user_message="hello"))
        # When
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind. Be brief.", name="Studio")
        # Then
        self.assertIn("Be kind. Be brief.", hook(session_id="s1", user_message="hello")["context"])
        self.assertIsNone(hook(session_id="s1", user_message="again"))

    def test_given_rendering_when_the_session_info_has_no_session_id_then_nothing_is_recorded(self):
        # Given / When
        for _id, content in self.ctx.sections:
            content({"profile_name": "scribe"})
        # Then
        self.assertFalse(os.path.exists(os.path.join(self.store.root, "mercury", "rules-seen")))


class RendererHookTests(unittest.TestCase):
    def test_given_a_renderer_with_a_recorder_when_section_zero_renders_then_the_recorder_gets_the_session_and_profile_once(self):
        # Given
        store = Store()
        try:
            calls = []
            render0 = rules.section_renderer(0, lambda: store.root, lambda: "scribe", on_render=lambda s, p: calls.append((s, p)))
            render1 = rules.section_renderer(1, lambda: store.root, lambda: "scribe", on_render=lambda s, p: calls.append((s, p)))
            # When
            render0({"session_id": "s9", "profile_name": "Pen"})
            render1({"session_id": "s9", "profile_name": "Pen"})
            # Then: only the first section records, with the session's own profile
            self.assertEqual(calls, [("s9", "Pen")])
        finally:
            store.close()


if __name__ == "__main__":
    unittest.main()
