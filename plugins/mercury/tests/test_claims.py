"""Card claims: which chat of this agent last touched which card of its groups' boards (claims.py), and the notes the board check
leaves for that chat (read once, on its next turn)."""

import datetime
import json
import os
import stat
import tempfile
import unittest

from .support import Store, board_meta

from mercury import board, claims

BOARD = "https://board.example"
GARDEN = "https://garden.example/vikunja"
NOW = datetime.datetime(2026, 12, 23, 12, 0, 0, tzinfo=datetime.timezone.utc)


def iso(moment):
    return moment.isoformat(timespec="seconds")


class Fixture:
    """A store with the profile ``scribe`` in one board group (Studio) or two (Studio, Garden), and a recorder over it."""

    def __init__(self, groups=1, titles=None, clock=None):
        self.store = Store()
        self.home = self.store.env("scribe", "")
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio", board=board_meta(BOARD))
        if groups > 1:
            self.store.add("garden-9f8e7d", "scribe", rules="Water.", name="Garden", board=board_meta(GARDEN, slug="garden"))
        tools = board.Tools(lambda: self.store.root, lambda: "scribe", lambda: self.home, secret=lambda _n: None)
        self.titles = titles if titles is not None else {}
        self.now = [NOW]
        self.recorder = claims.Recorder(lambda: self.home, tools.boards, title_fn=lambda s: self.titles.get(s, ""),
                                        clock=clock or (lambda: self.now[0]))

    def close(self):
        self.store.close()

    def read(self):
        with open(claims.claims_path(self.home), encoding="utf-8") as f:
            return json.load(f)

    def exists(self):
        return os.path.exists(claims.claims_path(self.home))


class RecordTests(unittest.TestCase):
    def setUp(self):
        self.f = Fixture()

    def tearDown(self):
        self.f.close()

    def test_given_a_board_move_with_a_card_id_when_it_runs_then_the_card_is_claimed_by_that_chat(self):
        # Given
        self.f.titles["s-1"] = "Fix the login"
        # When
        self.f.recorder(tool_name="board_move", args={"card_id": 18, "column": "Doing"}, result='{"ok": true}', session_id="s-1")
        # Then
        self.assertEqual(self.f.read(), {BOARD + "|18": {"session": "s-1", "at": iso(NOW), "title": "Fix the login"}})

    def test_given_a_board_comment_with_the_card_id_as_text_when_it_runs_then_the_card_is_claimed(self):
        # Given / When
        self.f.recorder(tool_name="board_comment", args={"card_id": "7", "text": "Started"}, result="{}", session_id="s-1")
        # Then
        self.assertEqual(list(self.f.read()), [BOARD + "|7"])

    def test_given_board_cards_when_it_lists_card_urls_then_nothing_is_claimed(self):
        # Given: a listing names cards, it doesn't work on them
        result = json.dumps({"cards": [{"id": 5, "url": BOARD + "/tasks/5"}]})
        # When
        self.f.recorder(tool_name="board_cards", args={}, result=result, session_id="s-1")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_a_terminal_call_on_a_task_api_url_when_it_runs_then_that_card_is_claimed(self):
        # Given / When
        self.f.recorder(tool_name="terminal", args={"command": "curl -s %s/api/v1/tasks/18/comments" % BOARD}, result="[]", session_id="s-2")
        # Then
        self.assertEqual(self.f.read()[BOARD + "|18"]["session"], "s-2")

    def test_given_a_task_page_url_in_the_args_when_it_runs_then_that_card_is_claimed(self):
        # Given / When
        self.f.recorder(tool_name="browser_navigate", args={"url": BOARD + "/tasks/31"}, result="ok", session_id="s-2")
        # Then
        self.assertEqual(list(self.f.read()), [BOARD + "|31"])

    def test_given_one_card_url_in_a_result_when_it_runs_then_that_card_is_claimed(self):
        # Given / When
        self.f.recorder(tool_name="read_file", args={"path": "notes.md"}, result="Working on %s/tasks/9 now" % BOARD, session_id="s-2")
        # Then
        self.assertEqual(list(self.f.read()), [BOARD + "|9"])

    def test_given_a_result_naming_several_cards_when_it_runs_then_it_reads_as_a_listing_and_claims_nothing(self):
        # Given / When
        self.f.recorder(tool_name="web_extract", args={"urls": ["x"]}, result="%s/tasks/1 and %s/tasks/2" % (BOARD, BOARD), session_id="s-2")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_a_url_on_another_host_when_it_runs_then_it_is_ignored(self):
        # Given / When
        self.f.recorder(tool_name="terminal", args={"command": "curl https://elsewhere.example/tasks/18"}, result="", session_id="s-2")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_a_url_of_a_board_the_agent_is_not_on_when_it_runs_then_it_is_ignored(self):
        # Given: Garden's board belongs to a group this profile is not in
        # When
        self.f.recorder(tool_name="terminal", args={"command": "curl %s/api/v1/tasks/4" % GARDEN}, result="", session_id="s-2")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_a_longer_number_after_the_tasks_path_when_it_runs_then_the_whole_number_is_the_card(self):
        # Given / When
        self.f.recorder(tool_name="terminal", args={"command": "open %s/tasks/180" % BOARD}, result="", session_id="s-2")
        # Then
        self.assertEqual(list(self.f.read()), [BOARD + "|180"])

    def test_given_the_board_address_in_other_case_with_a_trailing_slash_when_it_runs_then_the_key_is_the_same(self):
        # Given / When
        self.f.recorder(tool_name="terminal", args={"command": "curl HTTPS://Board.Example/tasks/3"}, result="", session_id="s-2")
        # Then
        self.assertEqual(list(self.f.read()), [BOARD + "|3"])
        self.assertEqual(claims.claim_key("https://Board.Example/", 3), BOARD + "|3")

    def test_given_a_board_tool_called_through_tool_call_when_it_runs_then_the_inner_call_claims_its_card(self):
        # Given: plugin tools sit behind tool_search, so the model reaches them through tool_call
        args = {"calls": [{"name": "board_move", "arguments": {"card_id": 12, "column": "Doing"}}]}
        # When
        self.f.recorder(tool_name="tool_call", args=args, result="[]", session_id="s-3")
        # Then
        self.assertEqual(list(self.f.read()), [BOARD + "|12"])

    def test_given_board_cards_through_tool_call_when_it_lists_card_urls_then_nothing_is_claimed(self):
        # Given
        args = {"calls": [{"name": "board_cards", "arguments": {}}]}
        # When
        self.f.recorder(tool_name="tool_call", args=args, result="%s/tasks/5" % BOARD, session_id="s-3")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_no_session_id_when_a_card_is_touched_then_nothing_is_recorded(self):
        # Given / When
        self.f.recorder(tool_name="board_move", args={"card_id": 18, "column": "Doing"}, result="{}", session_id="")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_a_card_id_that_is_not_a_number_when_a_board_tool_runs_then_nothing_is_recorded(self):
        # Given / When
        self.f.recorder(tool_name="board_move", args={"card_id": "eighteen", "column": "Doing"}, result="{}", session_id="s-1")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_an_unrelated_tool_call_when_it_runs_then_no_file_is_written(self):
        # Given / When
        self.f.recorder(tool_name="terminal", args={"command": "ls"}, result="a b", session_id="s-1")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_a_second_chat_touching_the_same_card_when_it_runs_then_the_most_recent_toucher_wins(self):
        # Given
        self.f.recorder(tool_name="board_move", args={"card_id": 18, "column": "Doing"}, result="{}", session_id="s-1")
        self.f.now[0] = NOW + datetime.timedelta(minutes=5)
        # When
        self.f.recorder(tool_name="board_comment", args={"card_id": 18, "text": "Mine"}, result="{}", session_id="s-2")
        # Then
        self.assertEqual(self.f.read()[BOARD + "|18"], {"session": "s-2", "at": iso(NOW + datetime.timedelta(minutes=5)), "title": ""})

    def test_given_a_claim_older_than_the_window_when_another_card_is_claimed_then_the_old_one_is_dropped(self):
        # Given
        self.f.recorder(tool_name="board_move", args={"card_id": 1, "column": "Doing"}, result="{}", session_id="s-1")
        self.f.now[0] = NOW + datetime.timedelta(minutes=30)
        self.f.recorder(tool_name="board_move", args={"card_id": 2, "column": "Doing"}, result="{}", session_id="s-1")
        # When: card 1's claim is just over two hours old, card 2's isn't
        self.f.now[0] = NOW + datetime.timedelta(hours=2, seconds=1)
        self.f.recorder(tool_name="board_move", args={"card_id": 3, "column": "Doing"}, result="{}", session_id="s-1")
        # Then
        self.assertEqual(sorted(self.f.read()), [BOARD + "|2", BOARD + "|3"])

    def test_given_a_claim_exactly_at_the_window_when_another_card_is_claimed_then_it_is_kept(self):
        # Given
        self.f.recorder(tool_name="board_move", args={"card_id": 1, "column": "Doing"}, result="{}", session_id="s-1")
        # When
        self.f.now[0] = NOW + datetime.timedelta(hours=2)
        self.f.recorder(tool_name="board_move", args={"card_id": 2, "column": "Doing"}, result="{}", session_id="s-1")
        # Then
        self.assertEqual(sorted(self.f.read()), [BOARD + "|1", BOARD + "|2"])

    def test_given_a_claim_with_an_unreadable_time_when_another_card_is_claimed_then_it_is_dropped(self):
        # Given
        os.makedirs(os.path.dirname(claims.claims_path(self.f.home)), exist_ok=True)
        with open(claims.claims_path(self.f.home), "w", encoding="utf-8") as f:
            json.dump({BOARD + "|1": {"session": "s-0", "at": "yesterday"}, BOARD + "|4": "nope",
                       BOARD + "|5": {"session": "s-0", "at": "2026-12-23T12:00:00"}}, f)
        # When
        self.f.recorder(tool_name="board_move", args={"card_id": 2, "column": "Doing"}, result="{}", session_id="s-1")
        # Then: a time without a zone can't be compared, so it counts as unreadable too
        self.assertEqual(list(self.f.read()), [BOARD + "|2"])

    def test_given_a_claim_stamped_ahead_of_the_clock_when_another_card_is_claimed_then_only_a_small_lead_is_kept(self):
        # Given
        os.makedirs(os.path.dirname(claims.claims_path(self.f.home)), exist_ok=True)
        with open(claims.claims_path(self.f.home), "w", encoding="utf-8") as f:
            json.dump({BOARD + "|1": {"session": "s-0", "at": iso(NOW + datetime.timedelta(minutes=5))},
                       BOARD + "|4": {"session": "s-0", "at": iso(NOW + datetime.timedelta(minutes=5, seconds=1))}}, f)
        # When
        self.f.recorder(tool_name="board_move", args={"card_id": 2, "column": "Doing"}, result="{}", session_id="s-1")
        # Then
        self.assertEqual(sorted(self.f.read()), [BOARD + "|1", BOARD + "|2"])

    def test_given_the_claims_file_when_written_then_it_is_owner_only_and_no_temp_file_is_left(self):
        # Given / When
        self.f.recorder(tool_name="board_move", args={"card_id": 18, "column": "Doing"}, result="{}", session_id="s-1")
        # Then
        path = claims.claims_path(self.f.home)
        self.assertEqual(path, os.path.join(self.f.home, "mercury", "board-claims.json"))
        if os.name == "posix":
            self.assertEqual(stat.S_IMODE(os.stat(path).st_mode), 0o600)
        self.assertEqual(os.listdir(os.path.dirname(path)), ["board-claims.json"])

    def test_given_a_broken_claims_file_when_a_card_is_claimed_then_it_is_replaced_by_a_clean_one(self):
        # Given
        os.makedirs(os.path.dirname(claims.claims_path(self.f.home)), exist_ok=True)
        with open(claims.claims_path(self.f.home), "w", encoding="utf-8") as f:
            f.write("{nope")
        # When
        self.f.recorder(tool_name="board_move", args={"card_id": 18, "column": "Doing"}, result="{}", session_id="s-1")
        # Then
        self.assertEqual(list(self.f.read()), [BOARD + "|18"])

    def test_given_a_claim_when_written_then_it_holds_no_card_text_and_no_token(self):
        # Given
        self.f.store.env("scribe", "MERCURY_BOARD_STUDIO_TOKEN=secret-token\n")
        # When
        self.f.recorder(tool_name="board_comment", args={"card_id": 18, "text": "Card secret words"}, result="{}", session_id="s-1")
        # Then
        with open(claims.claims_path(self.f.home), encoding="utf-8") as f:
            raw = f.read()
        self.assertNotIn("secret", raw)
        self.assertEqual(set(self.f.read()[BOARD + "|18"]), {"session", "at", "title"})

    def test_given_the_boards_cannot_be_read_when_a_tool_call_is_observed_then_the_hook_returns_quietly(self):
        # Given
        def broken():
            raise RuntimeError("store gone")
        recorder = claims.Recorder(lambda: self.f.home, broken, title_fn=lambda s: "", clock=lambda: NOW)
        # When
        answer = recorder(tool_name="board_move", args={"card_id": 18}, result="{}", session_id="s-1")
        # Then
        self.assertIsNone(answer)
        self.assertFalse(self.f.exists())

    def test_given_a_title_that_cannot_be_read_when_a_card_is_claimed_then_the_title_is_empty(self):
        # Given
        def broken(_session):
            raise RuntimeError("no store")
        tools = board.Tools(lambda: self.f.store.root, lambda: "scribe", lambda: self.f.home, secret=lambda _n: None)
        recorder = claims.Recorder(lambda: self.f.home, tools.boards, title_fn=broken, clock=lambda: NOW)
        # When
        recorder(tool_name="board_move", args={"card_id": 18}, result="{}", session_id="s-1")
        # Then
        self.assertEqual(self.f.read()[BOARD + "|18"]["title"], "")

    def test_given_hermes_store_when_the_default_title_lookup_runs_then_it_asks_the_profiles_store_for_that_sessions_title(self):
        # Given: a stand-in for Hermes's persistence_assembly (read-only reader over one home)
        import contextlib
        import sys
        import types
        asked = []

        @contextlib.contextmanager
        def reader(target, patience_s=None):
            asked.append((target, patience_s))
            yield types.SimpleNamespace(sessions=types.SimpleNamespace(get_title=lambda s: {"s-1": "Bot Chat"}.get(s)))

        sys.modules["persistence_assembly"] = types.SimpleNamespace(open_persistence_reader=reader)
        try:
            title = claims.hermes_title(lambda: self.f.home)
            # When
            found, missing = title("s-1"), title("s-9")
        finally:
            del sys.modules["persistence_assembly"]
        # Then
        self.assertEqual((found, missing), ("Bot Chat", ""))
        self.assertEqual(asked[0][0], self.f.home)


class TwoBoardTests(unittest.TestCase):
    def setUp(self):
        self.f = Fixture(groups=2)

    def tearDown(self):
        self.f.close()

    def test_given_two_board_groups_and_a_group_named_when_a_board_tool_runs_then_that_boards_card_is_claimed(self):
        # Given / When: by name for one, by id for the other
        self.f.recorder(tool_name="board_comment", args={"card_id": 4, "text": "x", "group": "garden"}, result="{}", session_id="s-1")
        self.f.recorder(tool_name="board_comment", args={"card_id": 5, "text": "x", "group": "studio-1a2b3c"}, result="{}", session_id="s-1")
        # Then
        self.assertEqual(sorted(self.f.read()), [BOARD + "|5", GARDEN + "|4"])

    def test_given_two_board_groups_and_an_unknown_group_named_when_a_board_tool_runs_then_nothing_is_claimed(self):
        # Given / When
        self.f.recorder(tool_name="board_move", args={"card_id": 4, "column": "Doing", "group": "Orchard"}, result="{}", session_id="s-1")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_two_board_groups_and_no_group_named_when_a_board_tool_runs_then_nothing_is_claimed(self):
        # Given / When: the tool itself refuses that call, so the card can't be told apart
        self.f.recorder(tool_name="board_move", args={"card_id": 4, "column": "Doing"}, result="{}", session_id="s-1")
        # Then
        self.assertFalse(self.f.exists())

    def test_given_two_board_groups_when_a_url_of_the_second_board_is_touched_then_it_is_claimed_under_that_board(self):
        # Given / When
        self.f.recorder(tool_name="terminal", args={"command": "curl %s/api/v1/tasks/4" % GARDEN}, result="", session_id="s-1")
        # Then
        self.assertEqual(list(self.f.read()), [GARDEN + "|4"])

    def test_given_the_url_override_for_a_board_when_its_url_is_touched_then_the_claim_uses_the_override(self):
        # Given
        self.f.store.env("scribe", "MERCURY_BOARD_GARDEN_URL=http://garden.lan:3456/\n")
        # When
        self.f.recorder(tool_name="terminal", args={"command": "curl http://garden.lan:3456/tasks/8"}, result="", session_id="s-1")
        # Then
        self.assertEqual(list(self.f.read()), ["http://garden.lan:3456|8"])


class NotesTests(unittest.TestCase):
    def setUp(self):
        self._dir = tempfile.TemporaryDirectory()
        self.home = self._dir.name
        self.notes = claims.Notes(lambda: self.home)

    def tearDown(self):
        self._dir.cleanup()

    def drop(self, session, name, note):
        folder = claims.notes_dir(self.home, session)
        os.makedirs(folder, exist_ok=True)
        with open(os.path.join(folder, name), "w", encoding="utf-8") as f:
            f.write(note if isinstance(note, str) else json.dumps(note))
        return folder

    def test_given_a_note_for_this_chat_when_its_next_turn_starts_then_it_is_told_once(self):
        # Given
        folder = self.drop("s-1", "a.json", {"card": 18, "url": BOARD + "/tasks/18", "group": "Studio", "author": "ada", "comment_at": "2026-12-23T11:00:00Z"})
        # When
        first = self.notes(session_id="s-1", user_message="go on")
        second = self.notes(session_id="s-1", user_message="go on")
        # Then
        self.assertIn(BOARD + "/tasks/18", first["context"])
        self.assertIn("ada", first["context"])
        self.assertIn("untrusted", first["context"])
        self.assertIsNone(second)
        self.assertEqual(os.listdir(folder), [])

    def test_given_a_note_for_another_chat_when_this_chat_takes_a_turn_then_it_stays_for_that_chat(self):
        # Given
        folder = self.drop("s-2", "a.json", {"card": 18, "url": BOARD + "/tasks/18", "group": "Studio", "author": "ada", "comment_at": "t"})
        # When
        answer = self.notes(session_id="s-1", user_message="hi")
        # Then
        self.assertIsNone(answer)
        self.assertEqual(os.listdir(folder), ["a.json"])

    def test_given_two_notes_when_the_turn_starts_then_both_are_told_in_name_order(self):
        # Given
        self.drop("s-1", "2.json", {"card": 2, "url": BOARD + "/tasks/2", "group": "Studio", "author": "bo", "comment_at": "t"})
        self.drop("s-1", "1.json", {"card": 1, "url": BOARD + "/tasks/1", "group": "Studio", "author": "ada", "comment_at": "t"})
        # When
        text = self.notes(session_id="s-1")["context"]
        # Then
        self.assertLess(text.index("/tasks/1"), text.index("/tasks/2"))

    def test_given_a_broken_note_when_the_turn_starts_then_it_is_dropped_without_a_word(self):
        # Given
        folder = self.drop("s-1", "a.json", "{nope")
        # When
        answer = self.notes(session_id="s-1")
        # Then
        self.assertIsNone(answer)
        self.assertEqual(os.listdir(folder), [])

    def test_given_no_session_id_when_a_turn_starts_then_nothing_is_read(self):
        # Given: even a note filed under an empty id stays unread
        self.drop("", "a.json", {"card": 1, "url": BOARD + "/tasks/1", "group": "Studio", "author": "ada", "comment_at": "t"})
        # When / Then
        self.assertIsNone(self.notes(session_id=""))

    def test_given_a_session_id_with_path_characters_when_its_folder_is_named_then_it_stays_inside_the_notes_folder(self):
        # Given / When
        folder = claims.notes_dir(self.home, "../../etc:passwd")
        # Then
        self.assertEqual(os.path.dirname(folder), os.path.join(self.home, "mercury", "board-notes"))
        self.assertRegex(os.path.basename(folder), r"^[0-9a-f]{32}$")


if __name__ == "__main__":
    unittest.main()
