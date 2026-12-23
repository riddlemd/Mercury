"""The board tools read every open card, not only the first page of 100."""

import json
import unittest

from .test_board import BoardToolsBase


class PaginationTests(BoardToolsBase):
    def setUp(self):
        super().setUp()
        self.vikunja.add_cards(130, bucket=101)  # ids 10..139: with cards 1 and 2 that is 132, over two pages

    def test_given_more_open_cards_than_a_page_when_listed_then_every_card_is_there_with_its_column(self):
        # Given / When
        result = self.call("cards")
        # Then
        ids = sorted(c["id"] for c in result["cards"])
        self.assertEqual(ids, [1, 2] + list(range(10, 140)))
        columns = {c["id"]: c["column"] for c in result["cards"]}
        self.assertEqual((columns[1], columns[2], columns[10], columns[139]), ("Backlog", "Doing", "To do", "To do"))

    def test_given_a_short_last_page_when_listed_then_no_further_page_is_asked_for(self):
        # Given / When
        self.call("cards")
        # Then
        pages = [q["page"][0] for (m, p, q, b) in self.vikunja.requests if p == "/api/v1/tasks"]
        self.assertEqual(pages, ["1", "2"])
        column_pages = [q["page"][0] for (m, p, q, b) in self.vikunja.requests if p.endswith("/views/30/tasks")]
        self.assertEqual(column_pages, ["1", "2"])

    def test_given_a_card_on_the_second_page_when_moved_then_it_counts_as_the_bots_own(self):
        # Given / When
        result = self.call("move", card_id=139, column="Doing")
        # Then
        self.assertTrue(result["ok"])
        self.assertEqual([m[0] for m in self.vikunja.moves], [139])

    def test_given_exactly_one_page_of_cards_when_listed_then_the_board_is_asked_once_more_and_stops(self):
        # Given: 98 more cards make 100 in all
        self.vikunja.tasks = {k: v for k, v in self.vikunja.tasks.items() if k < 10}
        for b in self.vikunja.buckets:
            b["tasks"] = [i for i in b["tasks"] if i < 10]
        self.vikunja.add_cards(98, bucket=101)
        self.vikunja.requests.clear()
        # When
        result = self.call("cards")
        # Then
        self.assertEqual(len(result["cards"]), 100)
        pages = [q["page"][0] for (m, p, q, b) in self.vikunja.requests if p == "/api/v1/tasks"]
        self.assertEqual(pages, ["1", "2"])

    def test_given_a_board_that_ignores_the_page_number_when_listed_then_it_still_ends(self):
        # Given: every page answers the same first 100 cards
        original = self.vikunja._page
        self.vikunja._page = lambda rows, query: original(rows, {"per_page": query.get("per_page", ["50"]), "page": ["1"]})
        # When
        result = self.call("cards")
        # Then
        self.assertEqual(len(result["cards"]), 100)
        asked = [p for (m, p, q, b) in self.vikunja.requests if p == "/api/v1/tasks" or p.endswith("/tasks")]
        self.assertLessEqual(len(asked), 4)


if __name__ == "__main__":
    unittest.main()
