"""Group rules served by the plugin: what each new session's prompt section holds for the session's profile."""

import os
import unittest
from types import MappingProxyType

from .support import Store

from mercury import rules


class RulesFilesTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def section(self, profile, index=0):
        render = rules.section_renderer(index, lambda: self.store.root, lambda: "fallback")
        return render(MappingProxyType({"profile_name": profile, "session_id": "s1"}))

    def test_given_no_store_when_rendered_then_the_section_is_empty(self):
        # Given: a root home without a mercury folder
        # When
        text = self.section("scribe")
        # Then
        self.assertEqual(text, "")

    def test_given_a_profile_in_no_group_when_rendered_then_nothing_is_read_for_it(self):
        # Given
        self.store.add("studio-1a2b3c", "other", rules="Be kind.", name="Studio")
        # When
        text = self.section("scribe")
        # Then
        self.assertEqual(text, "")

    def test_given_one_group_when_rendered_then_its_rules_follow_the_group_name_as_heading(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.\n\nReply with NO_REPLY.", name="Studio")
        # When
        text = self.section("scribe")
        # Then
        self.assertIn("### Studio", text)
        self.assertIn("Be kind.\n\nReply with NO_REPLY.", text)
        self.assertLess(text.index("### Studio"), text.index("Be kind."))

    def test_given_two_groups_when_rendered_then_both_appear_ordered_by_name(self):
        # Given: ids sort the other way round from names
        self.store.add("aaa-000001", "scribe", rules="Zeta rules.", name="Zeta")
        self.store.add("zzz-000002", "scribe", rules="Alpha rules.", name="Alpha")
        # When
        text = self.section("scribe")
        # Then
        self.assertLess(text.index("### Alpha"), text.index("### Zeta"))

    def test_given_names_with_path_pieces_when_checked_then_only_real_profile_names_pass(self):
        # Given / When / Then
        self.assertIsNone(rules.safe_profile("../scribe"))
        self.assertIsNone(rules.safe_profile("a/b"))
        self.assertIsNone(rules.safe_profile(""))
        self.assertEqual(rules.safe_profile(" scribe-2 "), "scribe-2")

    def test_given_the_session_profile_is_missing_when_rendered_then_the_plugin_profile_is_used(self):
        # Given
        self.store.add("studio-1a2b3c", "fallback", rules="Fallback rules.", name="Studio")
        render = rules.section_renderer(0, lambda: self.store.root, lambda: "fallback")
        # When
        text = render(MappingProxyType({"session_id": "s1"}))
        # Then
        self.assertIn("Fallback rules.", text)

    def test_given_a_profile_name_with_a_path_in_it_when_rendered_then_nothing_is_read(self):
        # Given: a rules file reachable only by walking up out of members/
        self.store.add("studio-1a2b3c", "scribe", rules="Secret.", name="Studio")
        # When
        text = self.section("../members/scribe")
        # Then
        self.assertEqual(text, "")

    def test_given_a_profile_name_in_other_case_when_rendered_then_its_file_is_found(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio")
        # When
        text = self.section("Scribe")
        # Then
        self.assertIn("Be kind.", text)

    def test_given_no_meta_file_when_rendered_then_the_group_file_name_is_the_heading(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", meta=False)
        self.store.group_md("studio-1a2b3c", "---\ngroup: \"Studio Team\"\nmembers:\n  - name: S\n---\n\nBody")
        # When
        text = self.section("scribe")
        # Then
        self.assertIn("### Studio Team", text)

    def test_given_no_meta_and_no_group_file_when_rendered_then_the_folder_id_is_the_heading(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", meta=False)
        # When
        text = self.section("scribe")
        # Then
        self.assertIn("### studio-1a2b3c", text)

    def test_given_an_empty_rules_file_when_rendered_then_that_group_is_left_out(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="   \n", name="Studio")
        # When
        text = self.section("scribe")
        # Then
        self.assertEqual(text, "")

    def test_given_a_meta_file_but_no_rules_file_when_rendered_then_that_group_is_left_out(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules=None, name="Studio")
        # When
        text = self.section("scribe")
        # Then
        self.assertEqual(text, "")

    def test_given_a_folder_whose_name_is_not_a_store_id_when_rendered_then_it_is_skipped(self):
        # Given
        self.store.add("Not An Id", "scribe", rules="Odd.", name="Odd")
        # When
        text = self.section("scribe")
        # Then
        self.assertEqual(text, "")

    def test_given_a_broken_meta_file_when_rendered_then_the_rules_still_show(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", meta=False)
        with open(os.path.join(self.store.group_dir("studio-1a2b3c"), "members", "scribe.json"), "w") as f:
            f.write("{not json")
        # When
        text = self.section("scribe")
        # Then
        self.assertIn("Be kind.", text)


class RenamedProfileTests(unittest.TestCase):
    """A renamed profile keeps its rules: its home (and permanent id) moved, its rules file still carries the old name until Mercury
    rewrites it, so the file whose details name the profile's agent id is served."""

    ID = "0f8e4b2a-1111-4222-8333-944455556666"

    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def _give_id(self, profile, agent_id):
        folder = os.path.join(self.store.root, "profiles", profile, "mercury")
        os.makedirs(folder, exist_ok=True)
        with open(os.path.join(folder, "agent-id.json"), "w", encoding="utf-8") as f:
            f.write('{"id": "%s"}' % agent_id)

    def section(self, profile):
        render = rules.section_renderer(0, lambda: self.store.root, lambda: "fallback")
        return render(MappingProxyType({"profile_name": profile, "session_id": "s1"}))

    def test_given_a_renamed_profile_whose_id_matches_an_old_rules_file_when_rendered_then_those_rules_are_served(self):
        # Given: scribe was renamed scribe-mac
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio", agent_id=self.ID)
        self._give_id("scribe-mac", self.ID)
        # When
        text = self.section("scribe-mac")
        # Then
        self.assertIn("### Studio", text)
        self.assertIn("Be kind.", text)

    def test_given_a_profile_whose_id_matches_no_rules_file_when_rendered_then_nothing_is_served(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio", agent_id=self.ID)
        self._give_id("newcomer", "aaaaaaaa-0000-4000-8000-000000000001")
        # When / Then
        self.assertEqual(self.section("newcomer"), "")

    def test_given_a_file_under_the_profiles_own_name_when_rendered_then_it_wins_over_the_id(self):
        # Given: Mercury already rewrote the files under the new name
        self.store.add("studio-1a2b3c", "scribe", rules="Old copy.", name="Studio", agent_id=self.ID)
        self.store.add("studio-1a2b3c", "scribe-mac", rules="New copy.", name="Studio", agent_id=self.ID)
        self._give_id("scribe-mac", self.ID)
        # When
        text = self.section("scribe-mac")
        # Then
        self.assertIn("New copy.", text)
        self.assertNotIn("Old copy.", text)


class BudgetTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def sections(self, profile="scribe"):
        return [rules.section_renderer(i, lambda: self.store.root, lambda: "x")(MappingProxyType({"profile_name": profile}))
                for i in range(len(rules.SECTION_IDS))]

    def test_given_rules_that_fit_when_rendered_then_the_second_section_is_empty(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Short.", name="Studio")
        # When
        first, second = self.sections()
        # Then
        self.assertIn("Short.", first)
        self.assertEqual(second, "")

    def test_given_two_groups_too_long_for_one_section_when_rendered_then_the_second_group_moves_to_the_next_section(self):
        # Given
        self.store.add("alpha-000001", "scribe", rules="A" * 3000, name="Alpha")
        self.store.add("beta-000002", "scribe", rules="B" * 3000, name="Beta")
        # When
        first, second = self.sections()
        # Then
        self.assertIn("### Alpha", first)
        self.assertNotIn("### Beta", first)
        self.assertIn("### Beta", second)
        self.assertLessEqual(len(first), rules.MAX_CHARS)
        self.assertLessEqual(len(first) + len(second), rules.TOTAL_CHARS)

    def test_given_one_group_longer_than_a_section_when_rendered_then_it_is_cut_with_a_note(self):
        # Given
        self.store.add("alpha-000001", "scribe", rules="A" * 9000, name="Alpha")
        # When
        first, second = self.sections()
        # Then
        self.assertLessEqual(len(first), rules.MAX_CHARS)
        self.assertIn(rules.CUT_NOTE, first)
        self.assertEqual(second, "")

    def test_given_groups_with_no_room_left_when_rendered_then_the_last_section_names_them(self):
        # Given
        self.store.add("alpha-000001", "scribe", rules="A" * 3800, name="Alpha")
        self.store.add("beta-000002", "scribe", rules="B" * 1500, name="Beta")
        self.store.add("gamma-000003", "scribe", rules="C" * 3000, name="Gamma")
        # When
        first, second = self.sections()
        # Then
        self.assertNotIn("CCC", first + second)
        self.assertIn("Gamma", second)
        self.assertLessEqual(len(first) + len(second), rules.TOTAL_CHARS)

    def test_given_a_section_index_past_the_last_when_rendered_then_it_is_empty(self):
        # Given: enough rules to fill both sections
        self.store.add("alpha-000001", "scribe", rules="A" * 3000, name="Alpha")
        self.store.add("beta-000002", "scribe", rules="B" * 3000, name="Beta")
        # When
        text = rules.section_renderer(5, lambda: self.store.root, lambda: "x")(MappingProxyType({"profile_name": "scribe"}))
        # Then
        self.assertEqual(text, "")

    def test_given_a_full_first_section_when_the_second_fills_then_it_shares_hermes_total_budget(self):
        # Given: the second group would fit a section of its own, but not what the total leaves after the first
        self.store.add("alpha-000001", "scribe", rules="A" * 3800, name="Alpha")
        self.store.add("beta-000002", "scribe", rules="B" * 3750, name="Beta")
        # When
        first, second = self.sections()
        # Then
        self.assertIn(rules.CUT_NOTE, second)
        self.assertLessEqual(len(first) + len(second), rules.TOTAL_CHARS)


class SoulGuardTests(unittest.TestCase):
    MARKER = "<!-- collab-group:studio -->"

    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def section(self, profile):
        return rules.section_renderer(0, lambda: self.store.root, lambda: "x")(MappingProxyType({"profile_name": profile}))

    def test_given_the_profiles_soul_still_holds_the_groups_block_when_rendered_then_that_group_is_skipped(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Studio rules.", name="Studio", marker=self.MARKER)
        self.store.add("lab-000009", "scribe", rules="Lab rules.", name="Lab", marker="<!-- collab-group:lab -->")
        self.store.soul("scribe", "I am Scribe.\n\n" + self.MARKER + "\nOld rules.\n<!-- /collab-group:studio -->\n")
        # When
        text = self.section("scribe")
        # Then
        self.assertNotIn("Studio rules.", text)
        self.assertIn("Lab rules.", text)

    def test_given_a_soul_without_the_block_when_rendered_then_the_group_is_served(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Studio rules.", name="Studio", marker=self.MARKER)
        self.store.soul("scribe", "I am Scribe.\n")
        # When
        text = self.section("scribe")
        # Then
        self.assertIn("Studio rules.", text)

    def test_given_the_default_profile_when_rendered_then_its_soul_is_read_from_the_root_home(self):
        # Given
        self.store.add("studio-1a2b3c", "default", rules="Studio rules.", name="Studio", marker=self.MARKER)
        self.store.soul("default", self.MARKER + "\nOld.\n<!-- /collab-group:studio -->\n")
        # When
        text = self.section("default")
        # Then
        self.assertEqual(text, "")

    def test_given_a_details_file_without_a_marker_when_rendered_then_the_soul_is_not_consulted(self):
        # Given: an older Mercury wrote the details without the marker
        self.store.add("studio-1a2b3c", "scribe", rules="Studio rules.", name="Studio")
        self.store.soul("scribe", self.MARKER + "\nOld.\n<!-- /collab-group:studio -->\n")
        # When
        text = self.section("scribe")
        # Then
        self.assertIn("Studio rules.", text)

    def test_given_another_profiles_soul_holds_the_block_when_rendered_then_this_profile_still_gets_its_rules(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Studio rules.", name="Studio", marker=self.MARKER)
        self.store.soul("other", self.MARKER + "\nOld.\n<!-- /collab-group:studio -->\n")
        # When
        text = self.section("scribe")
        # Then
        self.assertIn("Studio rules.", text)


class RootHomeTests(unittest.TestCase):
    def test_given_a_named_profile_home_when_the_root_is_found_then_it_is_two_levels_up(self):
        # Given
        home = os.path.join(os.sep, "home", "u", ".hermes", "profiles", "scribe")
        # When
        root = rules.root_of(home)
        # Then
        self.assertEqual(root, os.path.join(os.sep, "home", "u", ".hermes"))

    def test_given_the_root_home_when_the_root_is_found_then_it_is_the_same_folder(self):
        # Given
        home = os.path.join(os.sep, "home", "u", ".hermes")
        # When
        root = rules.root_of(home)
        # Then
        self.assertEqual(root, home)

    def test_given_a_profile_when_its_home_is_built_then_default_is_the_root(self):
        # Given / When / Then
        self.assertEqual(rules.profile_home("/r", "default"), "/r")
        self.assertEqual(rules.profile_home("/r", "scribe"), os.path.join("/r", "profiles", "scribe"))


if __name__ == "__main__":
    unittest.main()
