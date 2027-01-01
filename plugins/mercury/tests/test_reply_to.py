"""The pre_tool_call hook that adds 'Reply to: <reach>' to Hermes's message_agent when the target is a group member on a peer."""

import unittest

from .support import Store
from .test_agent_message import GROUP, FakeHermes
from .test_register import FakeContext

import mercury
from mercury import agent_message


class PeerTargetsTests(unittest.TestCase):
    def test_given_a_peer_slash_agent_target_when_read_then_it_is_that_peer_and_agent(self):
        # Given / When / Then
        self.assertEqual(agent_message.peer_targets("@box/Painter", ["box"]), [("box", "painter")])

    def test_given_a_bare_registered_peer_name_when_read_then_it_is_that_peers_default_agent(self):
        # Given / When / Then
        self.assertEqual(agent_message.peer_targets("Box", ["box"]), [("box", "default")])

    def test_given_a_local_name_when_read_then_there_are_no_peer_targets(self):
        # Given / When / Then
        self.assertIsNone(agent_message.peer_targets("helper", ["box"]))

    def test_given_a_peer_slash_agent_on_an_unregistered_peer_when_read_then_there_are_no_peer_targets(self):
        # Given / When / Then
        self.assertIsNone(agent_message.peer_targets("moon/far", ["box"]))

    def test_given_a_fan_out_mixing_a_peer_and_a_local_name_when_read_then_there_are_no_peer_targets(self):
        # Given / When / Then
        self.assertIsNone(agent_message.peer_targets("box/painter, helper", ["box"]))

    def test_given_a_fan_out_of_peers_when_read_then_each_is_listed(self):
        # Given / When / Then
        self.assertEqual(agent_message.peer_targets("box/painter,@moon/far", ["box", "moon"]), [("box", "painter"), ("moon", "far")])

    def test_given_an_empty_target_when_read_then_there_are_no_peer_targets(self):
        # Given / When / Then
        self.assertIsNone(agent_message.peer_targets(" , ", ["box"]))

    def test_given_a_trailing_comma_when_read_then_the_empty_name_is_dropped_as_hermes_does(self):
        # Given / When / Then
        self.assertEqual(agent_message.peer_targets("box/painter, ", ["box"]), [("box", "painter")])


class ReplyAddressTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()

    def tearDown(self):
        self.store.close()

    def test_given_a_reach_written_in_capitals_when_looked_up_then_it_still_names_that_member(self):
        # Given
        members = [("Studio", m) for m in agent_message.parse_members(GROUP.replace("reach: box/painter", "reach: Box/Painter"))]
        # When / Then
        self.assertEqual(agent_message.reply_address("box", "painter", members, "scribe", self.store.root, lambda: "Tower"), "tower/scribe")

    def test_given_two_groups_listing_the_target_and_the_sender_under_different_reaches_when_looked_up_then_there_is_no_address(self):
        # Given
        members = [("Studio", m) for m in agent_message.parse_members(GROUP)]
        members += [("Other", {"profile": "painter", "machine": "Box", "reach": "box/painter"}),
                    ("Other", {"profile": "scribe", "machine": "Tower", "reach": "tower-2/scribe"})]
        # When / Then
        self.assertIsNone(agent_message.reply_address("box", "painter", members, "scribe", self.store.root, lambda: "Tower"))


class WithReplyToTests(unittest.TestCase):
    def test_given_a_message_when_the_address_is_added_then_it_is_the_last_line_after_a_blank_line(self):
        # Given / When / Then
        self.assertEqual(agent_message.with_reply_to("Check the build\n\n", "tower/scribe"), "Check the build\n\nReply to: tower/scribe")

    def test_given_a_reply_to_line_in_any_case_when_checked_then_it_is_found(self):
        # Given / When / Then
        self.assertTrue(agent_message.has_reply_to("Hi\n  reply TO: box/x"))
        self.assertFalse(agent_message.has_reply_to("Please reply to: nobody"))


class HookTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio")
        self.store.group_md("studio-1a2b3c", GROUP)
        self.hermes = FakeHermes(peers=("box", "moon"))
        self.hook = agent_message.ReplyTo(lambda: self.store.root, lambda: "scribe", lambda: self.hermes, hostname_fn=lambda: "Tower")

    def tearDown(self):
        self.store.close()

    def call(self, **args):
        return self.hook(tool_name="message_agent", args=args, task_id="t", session_id="s")

    def test_given_a_group_member_on_a_peer_when_message_agent_runs_then_only_the_message_gets_the_senders_reach(self):
        # Given / When
        directive = self.call(target="box/painter", message="Check the build", expecting="pass or fail")
        # Then
        self.assertEqual(directive, {"action": "modify", "args": {"message": "Check the build\n\nReply to: tower/scribe"}})

    def test_given_a_local_target_when_message_agent_runs_then_the_message_ends_with_the_senders_handle_on_this_machine(self):
        # Given / When
        directive = self.call(target="helper", message="hi")
        # Then
        self.assertEqual(directive, {"action": "modify", "args": {"message": "hi\n\nReply to: scribe (this machine)"}})

    def test_given_a_local_target_written_with_an_at_sign_when_message_agent_runs_then_the_line_is_added(self):
        # Given / When
        directive = self.call(target="@helper", message="hi")
        # Then
        self.assertEqual(directive["args"]["message"], "hi\n\nReply to: scribe (this machine)")

    def test_given_a_local_target_and_no_group_when_message_agent_runs_then_the_line_is_still_added(self):
        # Given: a profile in no group still has a handle this machine answers to
        hook = agent_message.ReplyTo(lambda: self.store.root, lambda: "helper", lambda: self.hermes, hostname_fn=lambda: "Tower")
        # When
        directive = hook(tool_name="message_agent", args={"target": "scribe", "message": "hi"})
        # Then
        self.assertEqual(directive["args"]["message"], "hi\n\nReply to: helper (this machine)")

    def test_given_the_default_profile_when_it_messages_a_local_agent_then_the_line_uses_the_handle_hermes_routes_by(self):
        # Given: Hermes's _handle names the default profile 'hermes'
        self.hermes.handle = lambda name, names: "hermes" if name == "default" else name
        hook = agent_message.ReplyTo(lambda: self.store.root, lambda: "default", lambda: self.hermes, hostname_fn=lambda: "Tower")
        # When
        directive = hook(tool_name="message_agent", args={"target": "helper", "message": "hi"})
        # Then
        self.assertEqual(directive["args"]["message"], "hi\n\nReply to: hermes (this machine)")

    def test_given_the_handle_is_computed_from_the_roster_when_message_agent_runs_then_the_roster_names_are_passed(self):
        # Given
        seen = []
        self.hermes.handle = lambda name, names: (seen.append((name, list(names))), name)[1]
        # When
        self.call(target="helper", message="hi")
        # Then
        self.assertEqual(seen, [("scribe", ["default", "scribe", "helper"])])

    def test_given_a_fan_out_to_local_agents_when_message_agent_runs_then_the_line_is_added_once(self):
        # Given / When
        directive = self.call(target="helper, default", message="hi")
        # Then
        self.assertEqual(directive["args"]["message"], "hi\n\nReply to: scribe (this machine)")

    def test_given_a_target_shaped_like_a_peer_route_on_an_unregistered_peer_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target="ghost/far", message="hi"))

    def test_given_a_fan_out_mixing_a_bare_registered_peer_and_a_local_name_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target="box, helper", message="hi"))
        self.assertIsNone(self.call(target="@box, helper", message="hi"))

    def test_given_a_fan_out_mixing_an_at_prefixed_peer_route_and_a_local_name_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target="@box/painter, helper", message="hi"))

    def test_given_an_empty_target_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target=" , ", message="hi"))

    def test_given_a_local_cancel_or_reply_to_line_or_empty_message_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target="helper", message="hi", cancel="d-1"))
        self.assertIsNone(self.call(target="helper", message="hi\nReply to: scribe (this machine)"))
        self.assertIsNone(self.call(target="helper", message="  "))

    def test_given_a_local_line_would_push_the_body_over_hermess_limit_when_message_agent_runs_then_nothing_changes(self):
        # Given: FakeHermes allows 200 characters
        message = "x" * (200 - len("\n\nReply to: scribe (this machine)") + 1)
        # When / Then
        self.assertIsNone(self.call(target="helper", message=message))
        self.assertIsNotNone(self.call(target="helper", message=message[1:]))

    def test_given_local_typed_constraints_when_message_agent_runs_then_the_body_limit_counts_them(self):
        # Given
        message = "x" * (200 - len("\n\nReply to: scribe (this machine)") - len("\n\nReply needed: ok") + 1)
        # When / Then
        self.assertIsNone(self.call(target="helper", message=message, expecting="ok"))
        self.assertIsNotNone(self.call(target="helper", message=message[1:], expecting="ok"))

    def test_given_reading_the_roster_fails_when_a_local_message_agent_runs_then_the_call_goes_ahead_unchanged(self):
        # Given
        def boom(root):
            raise OSError("roster unreadable")
        self.hermes.roster = boom
        # When / Then
        self.assertIsNone(self.call(target="helper", message="hi"))

    def test_given_hermes_without_the_pieces_when_a_local_message_agent_runs_then_nothing_changes(self):
        # Given
        hook = agent_message.ReplyTo(lambda: self.store.root, lambda: "scribe", lambda: None, hostname_fn=lambda: "Tower")
        # When / Then
        self.assertIsNone(hook(tool_name="message_agent", args={"target": "helper", "message": "hi"}))

    def test_given_a_peer_target_when_message_agent_runs_then_the_line_is_still_the_peer_form(self):
        # Given / When
        directive = self.call(target="box/painter", message="hi")
        # Then
        self.assertNotIn("this machine", directive["args"]["message"])

    def test_given_a_peer_agent_in_no_shared_group_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target="box/stranger", message="hi"))

    def test_given_a_cancel_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target="box/painter", message="hi", cancel="d-1"))

    def test_given_another_tool_when_it_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.hook(tool_name="terminal", args={"target": "box/painter", "message": "hi"}))

    def test_given_a_message_that_already_has_a_reply_to_line_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target="box/painter", message="hi\nReply to: tower/scribe"))

    def test_given_an_empty_message_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target="box/painter", message="  "))

    def test_given_this_machine_is_no_member_machine_when_message_agent_runs_then_no_machine_is_guessed(self):
        # Given
        hook = agent_message.ReplyTo(lambda: self.store.root, lambda: "scribe", lambda: self.hermes, hostname_fn=lambda: "elsewhere")
        # When / Then
        self.assertIsNone(hook(tool_name="message_agent", args={"target": "box/painter", "message": "hi"}))

    def test_given_a_fan_out_to_peers_with_one_address_when_message_agent_runs_then_the_line_is_added(self):
        # Given / When
        directive = self.call(target="box/painter, moon/far", message="hi")
        # Then
        self.assertEqual(directive["args"]["message"], "hi\n\nReply to: tower/scribe")

    def test_given_a_fan_out_whose_targets_know_the_sender_by_different_reaches_when_message_agent_runs_then_nothing_changes(self):
        # Given: a second group, holding moon/far, lists this scribe as tower-2/scribe
        self.store.add("other-9z9z9z", "scribe", rules="Other.", name="Other")
        self.store.group_md("other-9z9z9z", "---\ngroup: Other\nmembers:\n  - profile: scribe\n    machine: Tower\n    reach: tower-2/scribe\n"
                                            "  - profile: ink\n    machine: Moon\n    reach: moon/ink\n---\n")
        # When / Then
        self.assertIsNone(self.call(target="box/painter, moon/ink", message="hi"))

    def test_given_a_fan_out_with_a_local_target_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.call(target="box/painter, helper", message="hi"))

    def test_given_the_line_would_push_the_body_over_hermess_limit_when_message_agent_runs_then_nothing_changes(self):
        # Given: FakeHermes allows 200 characters; the envelope adds "Reply needed: ..." after the message
        message = "x" * (200 - len("\n\nReply to: tower/scribe") - len("\n\nReply needed: ok") + 1)
        # When / Then
        self.assertIsNone(self.call(target="box/painter", message=message, expecting="ok"))
        self.assertIsNotNone(self.call(target="box/painter", message=message[1:], expecting="ok"))

    def test_given_hermes_without_the_pieces_when_message_agent_runs_then_nothing_changes(self):
        # Given
        hook = agent_message.ReplyTo(lambda: self.store.root, lambda: "scribe", lambda: None, hostname_fn=lambda: "Tower")
        # When / Then
        self.assertIsNone(hook(tool_name="message_agent", args={"target": "box/painter", "message": "hi"}))

    def test_given_reading_the_peers_fails_when_message_agent_runs_then_the_call_goes_ahead_unchanged(self):
        # Given
        def boom(root):
            raise OSError("config unreadable")
        self.hermes.peers = boom
        # When / Then
        self.assertIsNone(self.call(target="box/painter", message="hi"))

    def test_given_args_that_are_not_a_mapping_when_message_agent_runs_then_nothing_changes(self):
        # Given / When / Then
        self.assertIsNone(self.hook(tool_name="message_agent", args=None))


class RegisteredHookTests(unittest.TestCase):
    """The hook as Hermes gets it from register(): same answers through the registered callable."""

    def setUp(self):
        self.store = Store()
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio")
        self.store.group_md("studio-1a2b3c", GROUP)
        self.ctx = FakeContext()
        mercury.register(self.ctx, root=lambda: self.store.root, home=lambda: self.store.root)
        hooks = [h for name, h in self.ctx.hooks if name == "pre_tool_call"]
        self.assertEqual(len(hooks), 1)
        self.hook = hooks[0]
        hermes = FakeHermes(peers=("box",))
        self.hook._hermes, self.hook._hostname = (lambda: hermes), (lambda: "Tower")

    def tearDown(self):
        self.store.close()

    def test_given_a_group_peer_target_when_the_registered_hook_runs_then_it_returns_the_modify_directive(self):
        # Given / When
        directive = self.hook(tool_name="message_agent", args={"target": "box/painter", "message": "hi"}, task_id="t")
        # Then
        self.assertEqual(directive, {"action": "modify", "args": {"message": "hi\n\nReply to: tower/scribe"}})

    def test_given_a_local_target_when_the_registered_hook_runs_then_it_returns_the_this_machine_line(self):
        # Given
        self.hook._hermes = lambda: FakeHermes(peers=("box",))
        # When
        directive = self.hook(tool_name="message_agent", args={"target": "helper", "message": "hi"}, task_id="t")
        # Then
        self.assertEqual(directive, {"action": "modify", "args": {"message": "hi\n\nReply to: scribe (this machine)"}})

    def test_given_a_non_member_peer_or_a_cancel_when_the_registered_hook_runs_then_it_returns_none(self):
        # Given / When / Then
        self.assertIsNone(self.hook(tool_name="message_agent", args={"target": "box/stranger", "message": "hi"}))
        self.assertIsNone(self.hook(tool_name="message_agent", args={"target": "box/painter", "cancel": "d-1"}))


if __name__ == "__main__":
    unittest.main()
