"""The board token stays with the board's own host: a redirect elsewhere is not followed (board tools and board watch)."""

import json
import os
import types
import unittest

from .support import FakeVikunja, PLUGINS_DIR, Store, board_meta

from mercury import board

WATCH_PATH = os.path.join(os.path.dirname(PLUGINS_DIR), "src", "Mercury.Core", "Groups", "Board", "board_watch.py")


def load_watch():
    """The check script as Mercury renders it for an agent in no group (its HTTP helpers are what these tests read)."""
    with open(WATCH_PATH, encoding="utf-8") as f:
        text = f.read()
    for name, value in (("GROUPS", "[]"), ("JOB_NAME", "job"), ("STATE_NAME", "state")):
        text = text.replace('"__MERCURY_%s__"' % name, json.dumps(value))
    module = types.ModuleType("board_watch_under_test")
    exec(compile(text, WATCH_PATH, "exec"), module.__dict__)
    return module


class RedirectBase(unittest.TestCase):
    def setUp(self):
        self.board_host = FakeVikunja()
        self.other_host = FakeVikunja()  # accepts the same token: a leak would succeed

    def tearDown(self):
        self.board_host.close()
        self.other_host.close()


class BoardToolRedirectTests(RedirectBase):
    def client(self):
        return board.Vikunja(self.board_host.url, "good-token")

    def test_given_a_redirect_to_another_host_when_the_board_is_read_then_the_token_is_not_sent_there(self):
        # Given
        self.board_host.redirects["/api/v1/user"] = self.other_host.url + "/api/v1/user"
        # When
        with self.assertRaises(board.BoardError) as caught:
            self.client().me()
        # Then
        self.assertEqual(self.other_host.requests, [])
        self.assertIn("302", str(caught.exception))

    def test_given_a_redirect_to_another_port_of_the_same_machine_when_read_then_it_counts_as_another_host(self):
        # Given: 127.0.0.1 on a different port is a different origin
        self.board_host.redirects["/api/v1/user"] = self.other_host.url + "/api/v1/user"
        # When
        with self.assertRaises(board.BoardError):
            self.client().me()
        # Then
        self.assertEqual(self.other_host.auth, [])

    def test_given_a_redirect_within_the_board_when_read_then_it_is_followed_with_the_token(self):
        # Given
        self.board_host.redirects["/api/v1/user"] = "/api/v1/whoami"
        # When
        user = self.client().me()
        # Then
        self.assertEqual(user, "bot-scribe")
        self.assertEqual(self.board_host.auth, ["Bearer good-token", "Bearer good-token"])


class BoardWatchRedirectTests(RedirectBase):
    def setUp(self):
        super().setUp()
        self.watch = load_watch()

    def test_given_a_redirect_to_another_host_when_the_watch_reads_the_board_then_the_token_is_not_sent_there(self):
        # Given
        self.board_host.redirects["/api/v1/user"] = self.other_host.url + "/api/v1/user"
        # When
        with self.assertRaises(self.watch.TransientError) as caught:
            self.watch.get_json(self.board_host.url + "/api/v1/user", "good-token")
        # Then
        self.assertEqual(self.other_host.requests, [])
        self.assertIn("302", str(caught.exception))

    def test_given_a_redirect_within_the_board_when_the_watch_reads_it_then_it_is_followed(self):
        # Given
        self.board_host.redirects["/api/v1/user"] = "/api/v1/whoami"
        # When
        user = self.watch.get_json(self.board_host.url + "/api/v1/user", "good-token")
        # Then
        self.assertEqual(user["username"], "bot-scribe")


if __name__ == "__main__":
    unittest.main()
