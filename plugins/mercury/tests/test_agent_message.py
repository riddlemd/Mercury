"""agent_message: who a chat may message (its groups' members), where each goes, and what is handed to Hermes's delivery."""

import json
import os
import unittest
from pathlib import Path

from .support import Store

from mercury import agent_message

GROUP = """---
group: Studio
id: studio-1a2b3c
members:
  - name: Scribe
    profile: scribe
    machine: Tower
    tags: [macos]
    reach: tower/scribe
  - name: "Painter: Win"
    profile: painter
    machine: Box
    tags: [windows, x64]
    reach: box/painter
  - name: Helper
    profile: helper
    machine: Tower
    reach: tower/helper
  - name: Far
    profile: far
    machine: Moon
    reach: moon/far
---

# Collaboration group: Studio
"""


class FakeSender:
    def __init__(self, **fields):
        self.__dict__.update(fields)


class FakeHermes:
    """The Hermes pieces the tool uses, recording what it was handed."""

    def __init__(self, ack=None, peers=("box",), roster=("default", "scribe", "helper"), raises=None):
        self.calls = []
        self.ack = ack or {"status": "queued", "delivery_id": "d1", "to": "@x", "process_id": "proc_abc"}
        self._peers, self._roster, self.raises = list(peers), list(roster), raises
        self.Sender = FakeSender
        self.max_chars = 200
        self.completion_chars = 300
        self.no_reply_marker = "[no reply needed]"

    def send_gated(self, targets, reply, body, content_for, sender):
        if self.raises:
            raise self.raises
        self.calls.append({"targets": targets, "reply": reply, "body": body, "content": content_for(reply), "sender": sender})
        return json.dumps(self.ack)

    def peers(self, root):
        return list(self._peers)

    def roster(self, root):
        return [(n, Path(root) / "profiles" / n) for n in self._roster]

    def display_name(self, name, profile_dir, names):
        return name.capitalize()

    def handle(self, name, names):
        return name

    @staticmethod
    def envelope(message, constraints, expecting):
        extra = "\n".join(x for x in (constraints and "Constraints: " + constraints, expecting and "Reply needed: " + expecting) if x)
        return message.strip() + ("\n\n" + extra if extra else "")


class MemberFileTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def test_given_an_older_group_file_with_names_when_parsed_then_each_member_keeps_profile_and_reach_and_no_name(self):
        # Given / When
        members = agent_message.parse_members(GROUP)
        # Then
        self.assertEqual([(m["profile"], m["reach"]) for m in members],
                         [("scribe", "tower/scribe"), ("painter", "box/painter"), ("helper", "tower/helper"), ("far", "moon/far")])
        self.assertTrue(all("name" not in m for m in members))

    def test_given_a_member_without_a_reach_when_parsed_then_it_is_addressed_as_machine_slash_profile(self):
        # Given / When
        members = agent_message.parse_members("---\ngroup: G\nmembers:\n  - profile: desk\n    machine: Back Room\n---\n")
        # Then
        self.assertEqual(members[0]["reach"], "back room/desk")

    def test_given_list_fields_and_text_after_the_front_matter_when_parsed_then_neither_becomes_a_field_or_member(self):
        # Given
        text = GROUP.replace("---\n\n# Collaboration", "---\n  - name: Ghost\n    profile: ghost\n\n# Collaboration")
        # When
        members = agent_message.parse_members(text)
        # Then
        self.assertEqual(len(members), 4)
        self.assertNotIn("tags", members[0])

    def test_given_no_front_matter_when_parsed_then_there_are_no_members(self):
        # Given / When / Then
        self.assertEqual(agent_message.parse_members("# just text\nmembers:\n  - name: X\n    profile: x\n"), [])

    def test_given_two_groups_when_listing_then_only_the_group_holding_the_profiles_member_file_counts(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio")
        self.store.group_md("studio-1a2b3c", GROUP)
        self.store.add("other-9z9z9z", "someone", rules="Other.", name="Other")
        self.store.group_md("other-9z9z9z", GROUP.replace("Studio", "Other").replace("Scribe", "Nope"))
        # When
        found = agent_message.group_members(self.store.root, "scribe")
        # Then
        self.assertEqual({g for g, _m in found}, {"Studio"})
        self.assertEqual(len(found), 4)


class ResolveTests(unittest.TestCase):
    def setUp(self):
        self.members = [("Studio", m) for m in agent_message.parse_members(GROUP)]

    def resolve(self, target, me="scribe", peers=("box",), local=("default", "scribe", "helper")):
        return agent_message.resolve(target, self.members, list(peers), set(local), me)

    def test_given_a_member_on_a_peer_machine_when_named_by_reach_then_the_route_is_peer_slash_profile(self):
        # Given / When
        route, member = self.resolve("box/painter")
        # Then
        self.assertEqual(route, "box/painter")
        self.assertEqual(member["profile"], "painter")

    def test_given_an_old_display_name_when_used_as_target_then_it_names_no_member(self):
        # Given / When
        route, why = self.resolve("Painter: Win")
        # Then
        self.assertIsNone(route)
        self.assertIn("not a member", why)

    def test_given_a_member_on_this_machine_when_named_by_reach_then_the_route_is_the_bare_profile(self):
        # Given / When
        route, _ = self.resolve("TOWER/Helper")
        # Then
        self.assertEqual(route, "helper")

    def test_given_a_unique_profile_name_when_used_as_target_then_it_names_that_member(self):
        # Given / When
        route, _ = self.resolve("@painter")
        # Then
        self.assertEqual(route, "box/painter")

    def test_given_someone_outside_the_groups_when_named_then_it_is_refused_with_the_members_listed(self):
        # Given / When
        route, why = self.resolve("hermes")
        # Then
        self.assertIsNone(route)
        self.assertIn("not a member", why)
        self.assertIn("box/painter", why)
        self.assertNotIn("tower/scribe", why)

    def test_given_a_member_on_a_machine_with_no_peer_link_when_named_then_it_is_refused_as_unreachable(self):
        # Given / When
        route, why = self.resolve("moon/far")
        # Then
        self.assertIsNone(route)
        self.assertIn("no peer link to 'moon'", why)

    def test_given_several_targets_when_sent_then_it_is_refused(self):
        # Given / When
        route, why = self.resolve("tower/helper, box/painter")
        # Then
        self.assertIsNone(route)
        self.assertIn("one member per call", why)

    def test_given_the_senders_own_entry_when_named_then_it_is_refused(self):
        # Given / When
        route, why = self.resolve("tower/scribe")
        # Then
        self.assertIsNone(route)
        self.assertIn("That is you", why)

    def test_given_an_empty_target_when_sent_then_it_is_refused(self):
        # Given / When
        route, why = self.resolve("  ")
        # Then
        self.assertIsNone(route)
        self.assertIn("target is required", why)

    def test_given_a_profile_name_two_members_share_when_used_then_it_asks_for_the_reach(self):
        # Given
        self.members.append(("Other", {"profile": "painter", "reach": "tower/painter"}))
        # When
        route, why = self.resolve("painter", local=("default", "scribe", "helper", "painter"))
        # Then
        self.assertIsNone(route)
        self.assertIn("several members", why)


class SendTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio")
        self.store.group_md("studio-1a2b3c", GROUP)
        self.hermes = FakeHermes()
        self.tool = agent_message.Tool(lambda: self.store.root, lambda: "scribe", lambda: self.hermes)

    def tearDown(self):
        self.store.close()

    def send(self, **args):
        return json.loads(self.tool.send(args, task_id="task-1", session_id="sess-9"))

    def test_given_hermes_without_the_delivery_pieces_when_sending_then_it_refuses_plainly(self):
        # Given
        tool = agent_message.Tool(lambda: self.store.root, lambda: "scribe", lambda: None)
        # When
        answer = json.loads(tool.send({"target": "tower/helper", "message": "hi"}))
        # Then
        self.assertEqual(answer["error"], agent_message.UNSUPPORTED)

    def test_given_a_member_when_sending_then_hermes_gets_the_route_the_body_and_the_asking_chat(self):
        # Given / When
        answer = self.send(target="box/painter", message="  Check the build  ", expecting="pass or fail")
        # Then
        call = self.hermes.calls[0]
        self.assertEqual(answer, self.hermes.ack)
        self.assertEqual(call["targets"], ["box/painter"])
        self.assertTrue(call["reply"])
        self.assertEqual(call["body"], "Check the build\n\nReply needed: pass or fail")
        self.assertEqual((call["sender"].me, call["sender"].task_id, call["sender"].agent.session_id), ("scribe", "task-1", "sess-9"))
        self.assertIsNone(call["sender"].agent._turn_author)

    def test_given_a_member_when_sending_then_the_text_carries_the_senders_signature(self):
        # Given / When
        self.send(target="tower/helper", message="hello")
        # Then
        self.assertTrue(self.hermes.calls[0]["content"].startswith("Message from \U0001F916 Scribe (@scribe): hello"))

    def test_given_expects_reply_false_when_sending_then_it_goes_notify_only_with_the_marker(self):
        # Given / When
        self.send(target="tower/helper", message="fyi", expects_reply="false")
        # Then
        call = self.hermes.calls[0]
        self.assertFalse(call["reply"])
        self.assertIn("[no reply needed] fyi", call["content"])

    def test_given_someone_outside_the_groups_when_sending_then_nothing_reaches_hermes(self):
        # Given / When
        answer = self.send(target="hermes", message="hi")
        # Then
        self.assertIn("not a member", answer["error"])
        self.assertEqual(self.hermes.calls, [])

    def test_given_an_empty_message_when_sending_then_it_is_refused(self):
        # Given / When
        answer = self.send(target="tower/helper", message="   ")
        # Then
        self.assertIn("message is required", answer["error"])
        self.assertEqual(self.hermes.calls, [])

    def test_given_a_message_over_hermess_limit_when_sending_then_it_is_refused(self):
        # Given / When
        answer = self.send(target="tower/helper", message="x" * 201)
        # Then
        self.assertIn("too long (201 chars > 200)", answer["error"])

    def test_given_the_delivery_raises_when_sending_then_the_tool_answers_with_the_error(self):
        # Given
        self.hermes.raises = RuntimeError("socket gone")
        # When
        answer = self.send(target="tower/helper", message="hi")
        # Then
        self.assertIn("socket gone", answer["error"])

    def test_given_a_profile_in_a_group_when_asked_then_the_tool_is_available(self):
        # Given / When / Then
        self.assertTrue(self.tool.available())

    def test_given_a_profile_in_no_group_when_asked_then_the_tool_is_not_available(self):
        # Given
        tool = agent_message.Tool(lambda: self.store.root, lambda: "nobody", lambda: self.hermes)
        # When / Then
        self.assertFalse(tool.available())


if __name__ == "__main__":
    unittest.main()
