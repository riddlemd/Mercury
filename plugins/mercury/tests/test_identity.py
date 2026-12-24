"""Which member of a collab group this computer is: its hostname, or the ``mercury.machine_name`` setting when present."""

import json
import os
import unittest

from .support import Store

from mercury import collab, identity


def _config(store, text):
    with open(os.path.join(store.root, "config.yaml"), "w", encoding="utf-8") as f:
        f.write(text)


def _group(machine="Studio-Mac", profile="scribe"):
    return ("---\ngroup: Studio\nid: studio-1a2b3c\nmembers:\n  - name: Scribe\n    profile: %s\n    machine: %s\n    reach: %s/%s\n---\n"
            % (profile, machine, machine.lower(), profile))


class MachineNameTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def test_given_no_setting_when_the_name_is_read_then_it_is_the_hostname(self):
        # Given
        host = lambda: "Studio-Mac"
        # When
        name, source = identity.my_name(self.store.root, host)
        # Then
        self.assertEqual((name, source), ("Studio-Mac", "hostname"))

    def test_given_a_setting_when_the_name_is_read_then_it_replaces_the_hostname(self):
        # Given
        _config(self.store, "model: x\nmercury:\n  machine_name: Tower\n")
        # When
        name, source = identity.my_name(self.store.root, lambda: "Studio-Mac")
        # Then
        self.assertEqual((name, source), ("Tower", "setting"))

    def test_given_a_blank_or_missing_setting_when_the_name_is_read_then_the_hostname_stands(self):
        for text in ("mercury:\n  machine_name: ''\n", "mercury:\n  other: 1\n", "model: x\n", "mercury: {}\n"):
            with self.subTest(text=text):
                # Given
                _config(self.store, text)
                # When
                name, source = identity.my_name(self.store.root, lambda: "Studio-Mac")
                # Then
                self.assertEqual((name, source), ("Studio-Mac", "hostname"))

    def test_given_quoted_values_when_scanned_then_the_quotes_and_trailing_comment_are_dropped(self):
        for text in ('mercury:\n  machine_name: "Tower"\n', "mercury:\n  machine_name: 'Tower'  # mine\n", "mercury:\n  machine_name: Tower\n"):
            with self.subTest(text=text):
                self.assertEqual(identity.scan_machine_name(text), "Tower")

    def test_given_a_machine_name_under_another_block_when_scanned_then_it_is_not_taken(self):
        # Given: the key under a different top-level block, and a mercury block without it followed by another block holding it
        text = "other:\n  machine_name: Wrong\nmercury:\n  x: 1\nmore:\n  machine_name: Wrong\n"
        # When / Then
        self.assertEqual(identity.scan_machine_name(text), "")

    def test_given_an_unreadable_config_when_the_name_is_read_then_the_hostname_stands(self):
        # Given: no config file at all
        # When
        name, source = identity.my_name(self.store.root, lambda: "Studio-Mac")
        # Then
        self.assertEqual((name, source), ("Studio-Mac", "hostname"))


class MatchTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def test_given_names_that_differ_only_in_case_or_domain_when_matched_then_they_are_the_same_machine(self):
        self.assertTrue(identity.same_machine("studio-mac", "Studio-Mac"))
        self.assertTrue(identity.same_machine("Studio-Mac.local", "studio-mac"))
        self.assertFalse(identity.same_machine("Studio-Mac", "Tower"))
        self.assertFalse(identity.same_machine("", ""))
        self.assertFalse(identity.same_machine("Studio-Mac", ""))

    def test_given_a_setting_when_a_member_machine_is_matched_then_the_hostname_no_longer_counts(self):
        # Given
        _config(self.store, "mercury:\n  machine_name: Tower\n")
        host = lambda: "Studio-Mac"
        # When / Then
        self.assertTrue(identity.is_this_machine("tower", self.store.root, host))
        self.assertFalse(identity.is_this_machine("Studio-Mac", self.store.root, host))

    def test_given_a_group_when_my_members_are_found_then_both_the_profile_and_the_machine_must_match(self):
        # Given
        group = collab.parse_group(_group(machine="Studio-Mac", profile="scribe"))
        host = lambda: "studio-mac"
        # When / Then
        self.assertEqual([m["reach"] for m in identity.my_members(group, "Scribe", self.store.root, host)], ["studio-mac/scribe"])
        self.assertEqual(identity.my_members(group, "other", self.store.root, host), [])
        self.assertEqual(identity.my_members(group, "scribe", self.store.root, lambda: "Tower"), [])

    def test_given_a_member_with_only_a_reach_when_matched_then_the_reach_machine_is_used(self):
        # Given
        group = {"members": [{"name": "A", "profile": "scribe", "machine": "", "reach": "Studio-Mac/scribe", "tags": []}]}
        # When / Then
        self.assertEqual(len(identity.my_members(group, "scribe", self.store.root, lambda: "studio-mac")), 1)


class AgentIdTests(unittest.TestCase):
    """The permanent id Mercury writes in each agent's home (``mercury/agent-id.json``) moves with a renamed profile."""

    ID = "0f8e4b2a-1111-4222-8333-944455556666"

    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def _give_id(self, profile, text):
        folder = os.path.join(self.store.root, "profiles", profile, "mercury")
        os.makedirs(folder, exist_ok=True)
        with open(os.path.join(folder, "agent-id.json"), "w", encoding="utf-8") as f:
            f.write(text)

    def _group(self, member_id):
        return collab.parse_group("---\ngroup: Studio\nmembers:\n  - profile: scribe\n    machine: Studio-Mac\n    reach: studio-mac/scribe\n    agent_id: %s\n---\n" % member_id)

    def test_given_the_agents_id_file_when_read_then_its_id_comes_back(self):
        # Given
        self._give_id("scribe", json.dumps({"id": self.ID.upper()}))
        # When / Then
        self.assertEqual(identity.agent_id(self.store.root, "scribe"), self.ID)
        self.assertEqual(identity.agent_id(self.store.root, "nobody"), "")

    def test_given_an_id_file_that_holds_no_usable_id_when_read_then_there_is_none(self):
        for text in ("not json", "[]", json.dumps({"id": "has spaces"}), json.dumps({"other": 1})):
            self._give_id("scribe", text)
            self.assertEqual(identity.agent_id(self.store.root, "scribe"), "", text)

    def test_given_a_renamed_profile_carrying_the_members_id_when_matched_then_it_is_that_member_before_mercury_updates_the_group(self):
        # Given: scribe was renamed scribe-mac; its home (and id file) moved with it, the group still names "scribe"
        self._give_id("scribe-mac", json.dumps({"id": self.ID}))
        # When
        mine = identity.my_members(self._group(self.ID), "scribe-mac", self.store.root, lambda: "studio-mac")
        # Then
        self.assertEqual([m["reach"] for m in mine], ["studio-mac/scribe"])

    def test_given_a_profile_of_the_members_name_holding_another_id_when_matched_then_it_is_not_that_member(self):
        # Given: a new agent took the old name; its id is its own
        self._give_id("scribe", json.dumps({"id": "aaaaaaaa-0000-4000-8000-000000000001"}))
        # When / Then
        self.assertEqual(identity.my_members(self._group(self.ID), "scribe", self.store.root, lambda: "studio-mac"), [])

    def test_given_no_id_file_when_matched_then_profile_and_machine_decide_as_before(self):
        # Given / When / Then
        self.assertEqual(len(identity.my_members(self._group(self.ID), "scribe", self.store.root, lambda: "studio-mac")), 1)


class ListTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.store.group_md("studio-1a2b3c", _group())

    def tearDown(self):
        self.store.close()

    def _list(self, profile, host):
        tool = collab.Tool(lambda: self.store.root, lambda: profile, hostname_fn=host)
        return json.loads(tool.run({"action": "list"}))

    def test_given_a_member_here_when_listed_then_the_group_names_it_and_the_machine_name_is_given(self):
        # Given / When
        answer = self._list("scribe", lambda: "STUDIO-MAC")
        # Then
        self.assertEqual(answer["groups"][0]["you"], "studio-mac/scribe")
        self.assertEqual(answer["this_machine"], {"name": "STUDIO-MAC", "source": "hostname"})

    def test_given_no_member_here_when_listed_then_the_group_says_you_are_not_in_it(self):
        # Given / When
        answer = self._list("scribe", lambda: "Tower")
        # Then
        self.assertIsNone(answer["groups"][0]["you"])


if __name__ == "__main__":
    unittest.main()
