"""collab_groups: what every agent is told about collab groups, and the tool that lists them and records change requests."""

import json
import os
import unittest

from .support import Store

from mercury import collab

STUDIO = """---
group: Studio
id: studio-1a2b3c
goal: Ship the Studio app on every platform.
repo: acme/studio
home: Tower
members:
  - name: Scribe
    profile: scribe
    machine: Tower
    tags: [macos, arm64]
    reach: tower/scribe
  - name: "Painter: Win"
    profile: painter
    machine: Box
    tags: [windows]
    reach: box/painter
task_board:
  kind: vikunja
  url: https://board.example
  project: 7
---

# Collaboration group: Studio
"""

SOLO = """---
group: Solo
id: solo-ffffff
members:
  - name: Only
    profile: only
    machine: Tower
    reach: tower/only
---
"""


def make_tool(store, profile="helper", peers=None, watcher=None):
    return collab.Tool(lambda: store.root, lambda: profile, peers_fn=(lambda: peers) if peers is not None else (lambda: None),
                       watcher_fn=watcher or (lambda request_id, path, task_id: False))


class CollabTests(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.store.group_md("studio-1a2b3c", STUDIO)

    def tearDown(self):
        self.store.close()

    def call(self, args, tool=None, **extra):
        return json.loads((tool or make_tool(self.store)).run(args, task_id="t1", session_id="s1", **extra))

    def requests(self):
        folder = os.path.join(self.store.root, "mercury", "requests")
        return sorted(os.listdir(folder)) if os.path.isdir(folder) else []

    # ---- awareness ----

    def test_given_an_agent_in_no_group_when_the_awareness_section_renders_then_it_names_the_feature_the_tool_and_the_groups(self):
        # Given: the store holds Studio, and this agent has no member file in it
        # When
        text = collab.awareness(self.store.root)
        # Then
        self.assertIn("Mercury", text)
        self.assertIn("not Hermes group chats", text)
        self.assertIn("collab_groups", text)
        self.assertIn("Studio", text)
        self.assertIn(": tower/scribe, box/painter", text)
        self.assertNotIn("Scribe", text)
        self.assertIn("never edit", text.lower())

    def test_given_no_groups_on_the_machine_when_the_awareness_section_renders_then_it_still_explains_the_feature(self):
        # Given
        empty = Store()
        try:
            # When
            text = collab.awareness(empty.root)
        finally:
            empty.close()
        # Then
        self.assertIn("collab_groups", text)
        self.assertIn("No groups", text)

    def test_given_the_same_store_when_the_section_renders_twice_then_the_text_is_identical(self):
        # Given / When
        first, second = collab.awareness(self.store.root), collab.awareness(self.store.root)
        # Then
        self.assertEqual(first, second)

    def test_given_many_large_groups_when_the_section_renders_then_it_fits_its_budget_and_says_how_many_it_left_out(self):
        # Given
        for i in range(40):
            self.store.group_md("g%02d-aaaaaa" % i, "---\ngroup: Group number %02d\ngoal: %s\nmembers:\n  - name: M\n    profile: m\n    machine: Tower\n    reach: tower/m\n---\n" % (i, "x" * 200))
        # When
        text = collab.awareness(self.store.root)
        # Then
        self.assertLessEqual(len(text), collab.MAX_CHARS)
        self.assertRegex(text, r"\+\d+ more")
        shown = [line for line in text.split("\n")[1:] if not line.startswith("+")]
        self.assertTrue(shown and all(line.startswith("- Group number") and len(line) > 60 for line in shown))

    def test_given_an_unreadable_group_file_when_the_section_renders_then_the_other_groups_still_show(self):
        # Given
        self.store.group_md("broken-000000", "no front matter at all")
        # When
        text = collab.awareness(self.store.root)
        # Then
        self.assertIn("Studio", text)

    # ---- list ----

    def test_given_groups_when_listed_then_each_has_goal_members_machines_reach_tags_and_board_kind(self):
        # Given / When
        answer = self.call({"action": "list"})
        # Then
        group = answer["groups"][0]
        self.assertEqual((group["name"], group["goal"], group["board"]), ("Studio", "Ship the Studio app on every platform.", "vikunja"))
        scribe = group["members"][0]
        self.assertEqual((scribe["profile"], scribe["machine"], scribe["reach"], scribe["tags"]), ("scribe", "Tower", "tower/scribe", ["macos", "arm64"]))
        self.assertNotIn("name", scribe)
        self.assertEqual(group["members"][1]["reach"], "box/painter")

    def test_given_a_list_call_when_it_runs_then_nothing_is_written(self):
        # Given / When
        self.call({"action": "list"})
        # Then
        self.assertEqual(self.requests(), [])

    # ---- request: validation ----

    def test_given_an_unknown_action_when_called_then_it_errors_with_the_valid_ones(self):
        # Given / When
        answer = self.call({"action": "delete"})
        # Then
        self.assertIn("list, request, status", answer["error"])

    def test_given_a_request_without_a_kind_when_called_then_it_errors_with_the_kinds(self):
        # Given / When
        answer = self.call({"action": "request"})
        # Then
        self.assertIn("add_member_new", answer["error"])
        self.assertEqual(self.requests(), [])

    def test_given_an_unknown_group_when_a_member_is_requested_then_it_names_the_groups_that_exist_and_writes_nothing(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "add_member_new", "group": "Nope", "machine": "Tower"})
        # Then
        self.assertIn("Nope", answer["error"])
        self.assertIn("Studio", answer["error"])
        self.assertEqual(self.requests(), [])

    def test_given_a_machine_no_group_or_peer_knows_when_a_member_is_requested_then_it_lists_the_known_machines(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "add_member_new", "group": "Studio", "machine": "Moon"})
        # Then
        self.assertIn("Moon", answer["error"])
        self.assertIn("Tower", answer["error"])
        self.assertIn("Box", answer["error"])

    def test_given_a_peer_machine_when_a_member_is_requested_there_then_it_is_accepted(self):
        # Given
        tool = make_tool(self.store, peers=["moon"])
        # When
        answer = self.call({"action": "request", "kind": "add_member_new", "group": "Studio", "machine": "Moon"}, tool=tool)
        # Then
        self.assertIn("request_id", answer)

    def test_given_the_same_agent_name_on_another_machine_when_a_member_is_requested_then_it_is_accepted(self):
        # Given: scribe is a member on Tower, not on Box
        # When
        answer = self.call({"action": "request", "kind": "add_member_existing", "group": "Studio", "machine": "Box", "profile": "scribe"})
        # Then
        self.assertIn("request_id", answer)

    def test_given_two_members_with_the_same_profile_when_removal_is_requested_by_it_then_it_asks_for_the_reach(self):
        # Given
        self.store.group_md("twins-aaaaaa", "---\ngroup: Twins\nmembers:\n  - profile: twin\n    machine: Tower\n    reach: tower/twin\n  - profile: twin\n    machine: Box\n    reach: box/twin\n---\n")
        # When
        answer = self.call({"action": "request", "kind": "remove_member", "group": "Twins", "member": "twin"})
        # Then
        self.assertIn("reach", answer["error"])

    def test_given_an_old_display_name_when_removal_is_requested_by_it_then_it_names_no_member(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "remove_member", "group": "Studio", "member": "Painter: Win"})
        # Then
        self.assertIn("is not a member", answer["error"])
        self.assertIn("box/painter", answer["error"])

    def test_given_an_empty_store_when_a_removal_is_requested_then_it_is_recorded_unverified_with_the_member_as_typed(self):
        # Given
        empty = Store()
        try:
            # When
            answer = self.call({"action": "request", "kind": "remove_member", "group": "kHost", "member": "moon/pac"}, tool=make_tool(empty))
            with open(os.path.join(empty.root, "mercury", "requests", answer["request_id"] + ".json"), encoding="utf-8") as f:
                saved = json.load(f)
        finally:
            empty.close()
        # Then
        self.assertEqual((saved["verified"], saved["args"]), (False, {"member": "moon/pac"}))

    def test_given_groups_stored_out_of_order_when_listed_then_they_come_back_by_name(self):
        # Given
        self.store.group_md("alpha-000001", "---\ngroup: alpha\nmembers:\n  - name: A\n    profile: a\n    machine: Tower\n    reach: tower/a\n---\n")
        self.store.group_md("zed-000002", "---\ngroup: Zed\nmembers:\n  - name: Z\n    profile: z\n    machine: Tower\n    reach: tower/z\n---\n")
        # When
        names = [g["name"] for g in self.call({"action": "list"})["groups"]]
        # Then
        self.assertEqual(names, ["alpha", "Studio", "Zed"])

    def test_given_a_request_id_that_climbs_out_of_the_folder_when_status_is_read_then_the_file_it_points_at_is_not_read(self):
        # Given: a file outside the folder that looks like this agent's request
        with open(os.path.join(self.store.root, "mercury", "x.json"), "w", encoding="utf-8") as f:
            json.dump({"kind": "remove_member", "group": "Secret", "asker": {"profile": "helper"}}, f)
        os.makedirs(os.path.join(self.store.root, "mercury", "requests"), exist_ok=True)
        # When
        answer = self.call({"action": "status", "request_id": "../x"})
        # Then
        self.assertIn("No request", answer["error"])

    def test_given_the_machine_in_other_case_when_a_member_is_requested_then_it_is_accepted(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "add_member_new", "group": "studio", "machine": "tower"})
        # Then
        self.assertIn("request_id", answer)

    def test_given_an_agent_already_in_the_group_when_it_is_requested_as_existing_then_it_errors_plainly(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "add_member_existing", "group": "Studio", "machine": "Tower", "profile": "Scribe"})
        # Then
        self.assertIn("already a member", answer["error"])
        self.assertEqual(self.requests(), [])

    def test_given_an_existing_agent_request_without_a_profile_when_called_then_it_asks_for_the_profile(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "add_member_existing", "group": "Studio", "machine": "Tower"})
        # Then
        self.assertIn("profile", answer["error"])

    def test_given_a_new_agent_name_that_is_not_a_profile_name_when_requested_then_it_errors(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "add_member_new", "group": "Studio", "machine": "Tower", "name": "Has Spaces/../x"})
        # Then
        self.assertIn("name", answer["error"])

    def test_given_a_new_agent_name_already_in_the_group_on_that_machine_when_requested_then_it_errors(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "add_member_new", "group": "Studio", "machine": "Tower", "name": "scribe"})
        # Then
        self.assertIn("already a member", answer["error"])

    def test_given_a_member_that_is_not_in_the_group_when_removal_is_requested_then_it_lists_the_members(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "remove_member", "group": "Studio", "member": "Ghost"})
        # Then
        self.assertIn("Ghost", answer["error"])
        self.assertIn("tower/scribe", answer["error"])

    def test_given_the_last_member_when_removal_is_requested_then_it_errors_that_a_group_needs_one(self):
        # Given
        self.store.group_md("solo-ffffff", SOLO)
        # When
        answer = self.call({"action": "request", "kind": "remove_member", "group": "Solo", "member": "Only"})
        # Then
        self.assertIn("needs one", answer["error"])

    def test_given_a_group_name_already_taken_when_a_group_is_requested_then_it_errors(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "create_group", "name": "studio", "goal": "x"})
        # Then
        self.assertIn("already exists", answer["error"])

    def test_given_a_group_request_without_a_name_when_called_then_it_asks_for_one(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "create_group"})
        # Then
        self.assertIn("name", answer["error"])

    def test_given_a_group_member_without_a_machine_when_a_group_is_requested_then_it_errors_naming_the_member(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "create_group", "name": "Fresh", "members": [{"name": "alpha"}]})
        # Then
        self.assertIn("machine", answer["error"])
        self.assertIn("alpha", answer["error"])

    # ---- request: recording ----

    def test_given_a_valid_new_member_request_when_recorded_then_a_file_holds_who_asked_and_what_and_the_tool_says_mercury_will_ask(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "add_member_new", "group": "Studio", "machine": "Box",
                            "name": "studio-box", "clone_from": "default", "tags": ["Windows", "x64"], "instructions": "Be brief."})
        # Then
        self.assertIn("Requested; Mercury will ask the user to confirm", answer["message"])
        self.assertRegex(answer["request_id"], r"^cr-[0-9a-f]{8}$")
        self.assertEqual(self.requests(), [answer["request_id"] + ".json"])
        with open(os.path.join(self.store.root, "mercury", "requests", answer["request_id"] + ".json"), encoding="utf-8") as f:
            saved = json.load(f)
        self.assertEqual((saved["kind"], saved["group"], saved["group_id"]), ("add_member_new", "Studio", "studio-1a2b3c"))
        self.assertEqual(saved["args"], {"machine": "Box", "name": "studio-box", "clone_from": "default", "tags": ["windows", "x64"], "instructions": "Be brief."})
        self.assertEqual((saved["asker"]["profile"], saved["asker"]["session_id"]), ("helper", "s1"))
        self.assertEqual(saved["version"], 1)

    def test_given_a_valid_removal_when_recorded_then_the_member_is_stored_by_profile_and_machine(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "remove_member", "group": "Studio", "member": "tower/scribe"})
        # Then
        with open(os.path.join(self.store.root, "mercury", "requests", answer["request_id"] + ".json"), encoding="utf-8") as f:
            saved = json.load(f)
        self.assertEqual(saved["args"], {"member": "tower/scribe", "profile": "scribe", "machine": "Tower"})

    def test_given_a_valid_group_request_with_members_when_recorded_then_the_members_are_kept(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "create_group", "name": "Fresh", "goal": "Try it", "repo": "acme/fresh",
                            "members": [{"machine": "Tower", "name": "fresh-tower"}, {"machine": "Box", "profile": "painter"}]})
        # Then
        with open(os.path.join(self.store.root, "mercury", "requests", answer["request_id"] + ".json"), encoding="utf-8") as f:
            saved = json.load(f)
        self.assertEqual(saved["group"], "Fresh")
        self.assertEqual(saved["args"]["goal"], "Try it")
        self.assertEqual(saved["args"]["members"], [{"machine": "Tower", "name": "fresh-tower"}, {"machine": "Box", "profile": "painter"}])

    def test_given_an_empty_store_when_a_member_is_requested_then_it_is_recorded_unverified_for_mercury_to_check(self):
        # Given
        empty = Store()
        try:
            # When
            answer = self.call({"action": "request", "kind": "add_member_new", "group": "kHost", "machine": "Anywhere"}, tool=make_tool(empty))
            with open(os.path.join(empty.root, "mercury", "requests", answer["request_id"] + ".json"), encoding="utf-8") as f:
                saved = json.load(f)
        finally:
            empty.close()
        # Then
        self.assertFalse(saved["verified"])
        self.assertEqual(saved["group"], "kHost")

    def test_given_a_valid_request_when_recorded_then_the_watcher_is_started_for_that_request_and_the_answer_says_so(self):
        # Given
        started = []
        tool = make_tool(self.store, watcher=lambda request_id, path, task_id: started.append((request_id, task_id)) or True)
        # When
        answer = self.call({"action": "request", "kind": "remove_member", "group": "Studio", "member": "tower/scribe"}, tool=tool)
        # Then
        self.assertEqual(started, [(answer["request_id"], "t1")])
        self.assertIn("woken", answer["message"].lower())

    def test_given_no_watcher_when_a_request_is_recorded_then_the_answer_tells_the_agent_to_poll_status(self):
        # Given / When
        answer = self.call({"action": "request", "kind": "remove_member", "group": "Studio", "member": "tower/scribe"})
        # Then
        self.assertIn("status", answer["message"])

    def test_given_an_invalid_request_when_called_then_no_watcher_is_started(self):
        # Given
        started = []
        tool = make_tool(self.store, watcher=lambda *a: started.append(a) or True)
        # When
        self.call({"action": "request", "kind": "remove_member", "group": "Studio", "member": "Ghost"}, tool=tool)
        # Then
        self.assertEqual(started, [])

    # ---- status ----

    def request_id(self):
        return self.call({"action": "request", "kind": "remove_member", "group": "Studio", "member": "tower/scribe"})["request_id"]

    def write_result(self, request_id, **fields):
        path = os.path.join(self.store.root, "mercury", "requests", request_id + ".result.json")
        with open(path, "w", encoding="utf-8") as f:
            json.dump(dict({"version": 1, "id": request_id}, **fields), f)

    def test_given_a_fresh_request_when_its_status_is_read_then_it_is_pending(self):
        # Given
        request_id = self.request_id()
        # When
        answer = self.call({"action": "status", "request_id": request_id})
        # Then
        self.assertEqual(answer["state"], "pending")

    def test_given_each_outcome_mercury_writes_when_status_is_read_then_the_state_and_reason_come_back(self):
        # Given
        for state, reason in (("approved", None), ("done", None), ("declined", "Not now"), ("failed", "Box is offline")):
            request_id = self.request_id()
            self.write_result(request_id, state=state, reason=reason)
            # When
            answer = self.call({"action": "status", "request_id": request_id})
            # Then
            self.assertEqual((answer["state"], answer.get("reason")), (state, reason))

    def test_given_a_state_mercury_never_writes_when_status_is_read_then_the_request_is_still_pending(self):
        # Given
        request_id = self.request_id()
        self.write_result(request_id, state="banana")
        # When
        answer = self.call({"action": "status", "request_id": request_id})
        # Then
        self.assertEqual(answer["state"], "pending")

    def test_given_an_unknown_request_id_when_status_is_read_then_it_errors(self):
        # Given / When
        answer = self.call({"action": "status", "request_id": "cr-00000000"})
        # Then
        self.assertIn("No request", answer["error"])

    def test_given_a_request_id_with_path_pieces_when_status_is_read_then_it_errors_without_reading_outside_the_folder(self):
        # Given / When
        answer = self.call({"action": "status", "request_id": "../../groups/studio-1a2b3c/group"})
        # Then
        self.assertIn("No request", answer["error"])

    def test_given_another_agents_request_when_status_is_read_then_it_is_refused(self):
        # Given
        request_id = self.request_id()
        # When
        answer = self.call({"action": "status", "request_id": request_id}, tool=make_tool(self.store, profile="intruder"))
        # Then
        self.assertIn("No request", answer["error"])

    def test_given_no_request_id_when_status_is_read_then_it_lists_this_agents_requests(self):
        # Given
        first = self.request_id()
        self.write_result(first, state="done")
        second = self.request_id()
        # When
        answer = self.call({"action": "status"})
        # Then
        self.assertEqual(sorted((r["request_id"], r["state"]) for r in answer["requests"]), sorted([(first, "done"), (second, "pending")]))

    # ---- the watcher's wording ----

    def test_given_a_result_when_the_outcome_is_worded_then_the_agent_hears_what_happened_and_the_reason(self):
        # Given / When
        done = collab.outcome_text("cr-1", {"state": "done"})
        declined = collab.outcome_text("cr-1", {"state": "declined", "reason": "Not now"})
        failed = collab.outcome_text("cr-1", {"state": "failed", "reason": "Box is offline"})
        # Then
        self.assertIn("done", done)
        self.assertIn("declined", declined)
        self.assertIn("Not now", declined)
        self.assertIn("Box is offline", failed)

    def test_given_a_result_already_there_when_the_watcher_runs_then_it_prints_the_outcome_and_exits_zero(self):
        # Given
        from mercury import request_watcher
        path = os.path.join(self.store.root, "r.json")
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"state": "declined", "reason": "Not now"}, f)
        # When
        text, code = request_watcher.watch(path, "cr-1", sleep=lambda s: self.fail("should not wait"))
        # Then
        self.assertEqual(code, 0)
        self.assertIn("declined", text)

    def test_given_only_an_approval_when_the_watcher_runs_then_it_keeps_waiting_for_how_it_went(self):
        # Given
        from mercury import request_watcher
        path = os.path.join(self.store.root, "r.json")
        with open(path, "w", encoding="utf-8") as f:
            json.dump({"state": "approved"}, f)
        sleeps = []

        def sleep(seconds):
            sleeps.append(seconds)
            with open(path, "w", encoding="utf-8") as f:
                json.dump({"state": "done"}, f)
        # When
        text, code = request_watcher.watch(path, "cr-1", sleep=sleep)
        # Then
        self.assertEqual((code, len(sleeps)), (0, 1))
        self.assertIn("done", text)

    def test_given_no_answer_within_the_budget_when_the_watcher_runs_then_it_exits_one_pointing_at_status(self):
        # Given
        from mercury import request_watcher
        ticks = iter([0, 1, 2, 3, 4, 5, 6])
        # When
        text, code = request_watcher.watch(os.path.join(self.store.root, "none.json"), "cr-1", poll=0, budget=3, sleep=lambda s: None, clock=lambda: next(ticks))
        # Then
        self.assertEqual(code, 1)
        self.assertIn("status", text)

    def test_given_the_tool_when_registered_data_is_read_then_the_schema_names_the_actions_and_kinds(self):
        # Given / When
        parameters = collab.SCHEMA["parameters"]
        # Then
        self.assertEqual(collab.SCHEMA["name"], "collab_groups")
        self.assertEqual(parameters["properties"]["action"]["enum"], ["list", "request", "status"])
        self.assertEqual(parameters["properties"]["kind"]["enum"], ["add_member_new", "add_member_existing", "remove_member", "create_group"])
        self.assertEqual(parameters["required"], ["action"])


if __name__ == "__main__":
    unittest.main()
