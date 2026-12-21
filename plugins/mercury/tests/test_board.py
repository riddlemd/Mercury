"""Board tools against a fake Vikunja: the cards assigned to the bot, moving its card, commenting."""

import json
import unittest

from .support import FakeVikunja, Store, board_meta

from mercury import board


class BoardToolsBase(unittest.TestCase):
    review = True
    project = "7"

    def setUp(self):
        self.store = Store()
        self.vikunja = FakeVikunja(review=self.review)
        self.meta = board_meta(self.vikunja.url, project=self.project)
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio", board=self.meta)
        self.home = self.store.env("scribe", "OTHER=1\nMERCURY_BOARD_STUDIO_TOKEN=\"good-token\"\n")
        self.secrets = {}
        self.tools = board.Tools(lambda: self.store.root, lambda: "scribe", lambda: self.home, secret=self.secrets.get)

    def tearDown(self):
        self.vikunja.close()
        self.store.close()

    def call(self, name, **args):
        return json.loads(getattr(self.tools, name)(args, session_id="s1"))


class CardsTests(BoardToolsBase):
    def test_given_cards_assigned_to_the_bot_when_listed_then_each_shows_its_column_backlog_included(self):
        # Given: card 1 in Backlog, card 2 in Doing, card 3 assigned to someone else
        # When
        result = self.call("cards")
        # Then
        cards = {c["id"]: c for c in result["cards"]}
        self.assertEqual(sorted(cards), [1, 2])
        self.assertEqual(cards[1]["column"], "Backlog")
        self.assertEqual(cards[2]["column"], "Doing")
        self.assertEqual(result["group"], "Studio")
        self.assertEqual(result["you"], "bot-scribe")

    def test_given_card_text_when_listed_then_it_is_marked_untrusted_and_stripped_of_markup(self):
        # Given / When
        result = self.call("cards")
        # Then
        self.assertIn("untrusted", result["note"].lower())
        first = next(c for c in result["cards"] if c["id"] == 1)
        self.assertEqual(first["excerpt"], "Draft them")

    def test_given_the_board_columns_when_listed_then_they_come_in_board_order(self):
        # Given / When
        result = self.call("cards")
        # Then
        self.assertEqual(result["columns"], ["Backlog", "To do", "Doing", "Review", "Done"])

    def test_given_the_token_is_in_the_secret_scope_when_listed_then_it_is_used_before_the_env_file(self):
        # Given
        self.store.env("scribe", "MERCURY_BOARD_STUDIO_TOKEN=wrong\n")
        self.secrets["MERCURY_BOARD_STUDIO_TOKEN"] = "good-token"
        # When
        result = self.call("cards")
        # Then
        self.assertNotIn("error", result)

    def test_given_no_token_when_listed_then_a_clear_message_names_the_env_variable(self):
        # Given
        self.store.env("scribe", "OTHER=1\n")
        # When
        result = self.call("cards")
        # Then
        self.assertIn("MERCURY_BOARD_STUDIO_TOKEN", result["error"])
        self.assertNotIn("Traceback", result["error"])

    def test_given_a_refused_token_when_listed_then_the_error_says_the_board_refused_it(self):
        # Given
        self.store.env("scribe", "MERCURY_BOARD_STUDIO_TOKEN=bad\n")
        # When
        result = self.call("cards")
        # Then
        self.assertIn("refused", result["error"])
        self.assertIn("401", result["error"])

    def test_given_an_unreachable_board_when_listed_then_the_error_says_so_without_a_traceback(self):
        # Given
        self.vikunja.close()
        # When
        result = self.call("cards")
        # Then
        self.assertIn("reach", result["error"])

    def test_given_the_profile_is_in_no_board_group_when_listed_then_it_is_told_so(self):
        # Given
        tools = board.Tools(lambda: self.store.root, lambda: "nobody", lambda: self.home, secret=self.secrets.get)
        # When
        result = json.loads(tools.cards({}))
        # Then
        self.assertIn("no group with a task board", result["error"])

    def test_given_two_board_groups_and_none_named_when_listed_then_the_error_lists_them(self):
        # Given
        self.store.add("lab-000009", "scribe", rules="Lab.", name="Lab", board=board_meta(self.vikunja.url, slug="lab-000009"))
        # When
        result = self.call("cards")
        # Then
        self.assertIn("Studio", result["error"])
        self.assertIn("Lab", result["error"])

    def test_given_two_board_groups_and_one_named_when_listed_then_that_group_is_used(self):
        # Given
        self.store.add("lab-000009", "scribe", rules="Lab.", name="Lab", board=board_meta(self.vikunja.url, slug="lab-000009"))
        # When
        result = self.call("cards", group="studio")
        # Then
        self.assertEqual(result["group"], "Studio")

    def test_given_the_token_env_points_at_another_board_url_when_listed_then_the_override_wins(self):
        # Given: the group's address is wrong, the machine's override is right
        self.meta["url"] = "http://127.0.0.1:9"
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio", board=self.meta)
        self.store.env("scribe", "MERCURY_BOARD_STUDIO_TOKEN=good-token\nMERCURY_BOARD_STUDIO_URL=%s\n" % self.vikunja.url)
        # When
        result = self.call("cards")
        # Then
        self.assertNotIn("error", result)


class MoveTests(BoardToolsBase):
    def test_given_a_username_override_on_this_machine_when_listed_then_it_is_who_the_bot_is(self):
        # Given
        self.store.env("scribe", "MERCURY_BOARD_STUDIO_TOKEN=good-token\nMERCURY_BOARD_STUDIO_USER=bot-other\n")
        # When
        result = self.call("cards")
        # Then
        self.assertEqual(result["you"], "bot-other")
        self.assertEqual([c["id"] for c in result["cards"]], [3])

    def test_given_an_unexpected_failure_when_a_tool_runs_then_it_answers_a_plain_error(self):
        # Given
        def boom(name):
            raise RuntimeError("secret store broke")
        tools = board.Tools(lambda: self.store.root, lambda: "scribe", lambda: self.home, secret=boom)
        # When
        result = json.loads(tools.cards({}))
        # Then
        self.assertIn("secret store broke", result["error"])
        self.assertNotIn("Traceback", result["error"])

    def test_given_the_bots_card_when_moved_to_a_named_column_then_the_board_moves_it_there(self):
        # Given / When
        result = self.call("move", card_id=1, column="doing")
        # Then
        self.assertEqual(self.vikunja.moves[0][:2], (1, 102))
        self.assertEqual(result["column"], "Doing")

    def test_given_an_unknown_column_when_moved_then_the_error_lists_the_columns(self):
        # Given / When
        result = self.call("move", card_id=1, column="Shipped")
        # Then
        self.assertIn("Backlog", result["error"])
        self.assertIn("Doing", result["error"])
        self.assertEqual(self.vikunja.moves, [])

    def test_given_a_card_assigned_to_someone_else_when_moved_then_it_is_refused(self):
        # Given / When
        result = self.call("move", card_id=3, column="Doing")
        # Then
        self.assertIn("isn't assigned to you", result["error"])
        self.assertEqual(self.vikunja.moves, [])

    def test_given_a_board_with_review_when_a_card_is_moved_to_done_then_it_is_refused(self):
        # Given / When
        result = self.call("move", card_id=2, column="Done")
        # Then
        self.assertIn("Review", result["error"])
        self.assertEqual(self.vikunja.moves, [])

    def test_given_a_card_id_that_is_not_a_number_when_moved_then_the_error_says_so(self):
        # Given / When
        result = self.call("move", card_id="abc", column="Doing")
        # Then
        self.assertIn("card_id", result["error"])

    def test_given_no_column_when_moved_then_the_error_says_so(self):
        # Given / When
        result = self.call("move", card_id=1, column="  ")
        # Then
        self.assertIn("column", result["error"])


class MoveWithoutReviewTests(BoardToolsBase):
    review = False

    def test_given_a_board_without_review_when_the_bot_moves_its_card_to_done_then_it_moves(self):
        # Given / When
        result = self.call("move", card_id=2, column="Done")
        # Then
        self.assertEqual(self.vikunja.moves[0][:2], (2, 104))
        self.assertNotIn("error", result)


class NoProjectTests(BoardToolsBase):
    project = ""

    def test_given_a_board_without_a_project_id_when_a_card_is_moved_then_the_error_says_a_project_is_needed(self):
        # Given / When
        result = self.call("move", card_id=1, column="Doing")
        # Then
        self.assertIn("project", result["error"])

    def test_given_a_board_without_a_project_id_when_listed_then_cards_show_without_columns(self):
        # Given / When
        result = self.call("cards")
        # Then
        self.assertEqual(sorted(c["id"] for c in result["cards"]), [1, 2])
        self.assertTrue(all(c["column"] == "" for c in result["cards"]))


class CommentTests(BoardToolsBase):
    def test_given_text_when_commented_then_the_board_gets_it_escaped_as_html(self):
        # Given / When
        result = self.call("comment", card_id=3, text="Done <b>now</b>\nsee PR")
        # Then
        self.assertEqual(self.vikunja.comments, [(3, "<p>Done &lt;b&gt;now&lt;/b&gt;<br>see PR</p>")])
        self.assertTrue(result["ok"])

    def test_given_empty_text_when_commented_then_nothing_is_sent(self):
        # Given / When
        result = self.call("comment", card_id=3, text="   ")
        # Then
        self.assertIn("text", result["error"])
        self.assertEqual(self.vikunja.comments, [])

    def test_given_the_board_refuses_when_commented_then_the_error_is_plain(self):
        # Given
        self.vikunja.fail_with = 403
        # When
        result = self.call("comment", card_id=3, text="Hi")
        # Then
        self.assertIn("refused", result["error"])


class AvailabilityTests(BoardToolsBase):
    def test_given_a_board_group_when_checked_then_the_tools_are_available(self):
        # Given / When / Then
        self.assertTrue(self.tools.available())

    def test_given_no_board_group_when_checked_then_the_tools_are_hidden(self):
        # Given
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio", board=None)
        # When / Then
        self.assertFalse(self.tools.available())

    def test_given_an_unreadable_store_when_checked_then_the_tools_are_hidden_without_raising(self):
        # Given
        tools = board.Tools(lambda: (_ for _ in ()).throw(OSError("gone")), lambda: "scribe", lambda: self.home)
        # When / Then
        self.assertFalse(tools.available())


if __name__ == "__main__":
    unittest.main()
