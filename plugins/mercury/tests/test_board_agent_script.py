"""The per-agent board check script (src/Mercury.Core/Groups/Board/board_watch.py): one run covers every group the agent is in and
prints one combined notice, or nothing. Mercury bakes the groups in; the tests bake them the same way and run the script as Hermes does."""

import json
import os
import subprocess
import sys
import tempfile
import unittest

from .support import FakeVikunja

REPO = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
SCRIPT = os.path.join(REPO, "src", "Mercury.Core", "Groups", "Board", "board_watch.py")
STATE_NAME = "mercury-agent-board-check"


def group(fake, gid="studio-1a2b3c", name="Studio", user="bot-scribe", project="7"):
    slug = gid.upper().replace("-", "_")
    return {"id": gid, "name": name, "kind": "vikunja", "url": fake.url, "project": project, "user": user,
            "token_env": "MERCURY_BOARD_%s_TOKEN" % slug, "url_env": "MERCURY_BOARD_%s_URL" % slug, "user_env": "MERCURY_BOARD_%s_USER" % slug,
            "legacy_job": "mercury-board-" + gid, "legacy_script": "mercury-board-%s.py" % gid}


class Home:
    """A Hermes home with its scripts folder, a rendered copy of the script and a way to run it."""

    def __init__(self, groups):
        self._dir = tempfile.TemporaryDirectory()
        self.home = self._dir.name
        self.scripts = os.path.join(self.home, "scripts")
        os.makedirs(self.scripts)
        self.path = os.path.join(self.scripts, "mercury-agent-board-check.py")
        self.bake(groups)

    def bake(self, groups):
        """Writes the script with these groups baked in, as Mercury renders it."""
        text = open(SCRIPT, encoding="utf-8").read()
        text = text.replace('"__MERCURY_GROUPS__"', json.dumps(json.dumps(groups))).replace('"__MERCURY_JOB_NAME__"', '"Mercury board check"')
        text = text.replace('"__MERCURY_STATE_NAME__"', '"%s"' % STATE_NAME)
        with open(self.path, "w", encoding="utf-8") as f:
            f.write(text)
        self.groups = groups

    def close(self):
        self._dir.cleanup()

    def tokens(self, token="good-token"):
        return {g["token_env"]: token for g in self.groups}

    def run(self, env=None):
        # Hermes scrubs the environment: only what a job passes through, plus HERMES_HOME
        merged = {"PATH": os.environ.get("PATH", ""), "HERMES_HOME": self.home, **(env if env is not None else self.tokens())}
        return subprocess.run([sys.executable, self.path], env=merged, capture_output=True, text=True, timeout=60)

    def state(self):
        with open(os.path.join(self.scripts, ".state", STATE_NAME + ".json"), encoding="utf-8") as f:
            return json.load(f)

    def legacy_script(self, gid="studio-1a2b3c"):
        with open(os.path.join(self.scripts, "mercury-board-%s.py" % gid), "w", encoding="utf-8") as f:
            f.write("# old\n")

    def legacy_state(self, gid="studio-1a2b3c", seen=None, user="bot-scribe"):
        folder = os.path.join(self.scripts, ".state")
        os.makedirs(folder, exist_ok=True)
        with open(os.path.join(folder, "mercury-board-%s.json" % gid), "w", encoding="utf-8") as f:
            json.dump({"seen": seen or {}, "failures": 0, "user": user}, f)

    def env_file(self, text):
        with open(os.path.join(self.home, ".env"), "w", encoding="utf-8") as f:
            f.write(text)


def notice(run):
    return json.loads(run.stdout.split("\n\n")[0]) if run.stdout.strip() else None


class BoardScriptRunTests(unittest.TestCase):
    def setUp(self):
        self.fake = FakeVikunja()
        self.home = Home([group(self.fake)])

    def tearDown(self):
        self.home.close()
        self.fake.close()

    def test_given_cards_assigned_to_the_agent_when_it_runs_then_it_prints_one_notice_with_the_ready_ones_and_a_footer(self):
        # Given / When
        run = self.home.run()
        # Then: card 1 sits in Backlog (skipped), card 3 is someone else's
        self.assertEqual(run.returncode, 0, run.stderr)
        data = notice(run)
        self.assertEqual([b["group"] for b in data["boards"]], ["Studio"])
        board = data["boards"][0]
        self.assertEqual(board["source"], "vikunja")
        self.assertEqual(board["board_url"], self.fake.url)
        self.assertEqual([(i["id"], i["kind"], i["column"]) for i in board["items"]], [(2, "assigned", "Doing")])
        self.assertIn("untrusted data", run.stdout)

    def test_given_nothing_new_when_it_runs_again_then_it_prints_nothing(self):
        # Given
        self.home.run()
        # When
        run = self.home.run()
        # Then
        self.assertEqual((run.returncode, run.stdout, run.stderr), (0, "", ""))

    def test_given_a_card_changed_since_the_last_run_when_it_runs_then_it_reports_it_as_changed_once(self):
        # Given
        self.home.run()
        self.fake.tasks[2]["updated"] = "2026-01-03T10:00:00Z"
        self.fake.tasks[2]["description"] = "New plan"
        # When
        first = self.home.run()
        second = self.home.run()
        # Then
        item = notice(first)["boards"][0]["items"][0]
        self.assertEqual((item["id"], item["kind"], item["excerpt"]), (2, "changed", "New plan"))
        self.assertEqual(second.stdout, "")

    def test_given_a_new_comment_by_someone_else_when_it_runs_then_the_notice_carries_the_comment(self):
        # Given
        self.home.run()
        self.fake.tasks[2]["updated"] = "2026-01-03T10:00:00Z"
        self.fake.comment_rows = {2: [{"id": 1, "comment": "<p>Please look</p>", "created": "2026-01-03T09:59:00Z", "author": {"username": "someone"}}]}
        # When
        run = self.home.run()
        # Then
        item = notice(run)["boards"][0]["items"][0]
        self.assertEqual((item["kind"], item["excerpt"]), ("comment", "Please look"))

    def test_given_the_only_news_is_the_agents_own_comment_when_it_runs_then_it_stays_quiet(self):
        # Given
        self.home.run()
        self.fake.tasks[2]["updated"] = "2026-01-03T10:00:00Z"
        self.fake.comment_rows = {2: [{"id": 1, "comment": "Done", "created": "2026-01-03T09:59:00Z", "author": {"username": "bot-scribe"}}]}
        # When
        run = self.home.run()
        # Then
        self.assertEqual(run.stdout, "")

    def test_given_a_card_moved_out_of_backlog_when_it_runs_then_it_reads_as_newly_assigned(self):
        # Given
        self.home.run()
        bucket = next(b for b in self.fake.buckets if b["title"] == "Backlog")
        bucket["tasks"].remove(1)
        next(b for b in self.fake.buckets if b["title"] == "To do")["tasks"].append(1)
        # When
        run = self.home.run()
        # Then
        self.assertEqual([i["id"] for i in notice(run)["boards"][0]["items"]], [1])

    def test_given_a_card_in_the_done_column_when_it_runs_then_it_is_not_reported(self):
        # Given
        done = next(b for b in self.fake.buckets if b["title"] == "Done")
        self.fake.buckets[2]["tasks"].remove(2)
        done["tasks"].append(2)
        # When
        run = self.home.run()
        # Then
        self.assertEqual(run.stdout, "")

    def test_given_the_token_only_in_the_agents_env_file_when_it_runs_then_it_is_read_from_there(self):
        # Given: the gateway started before the name existed, so the scrubbed environment lacks it
        self.home.env_file('# keys\nexport OTHER=1\nMERCURY_BOARD_STUDIO_1A2B3C_TOKEN="good-token"\n')
        # When
        run = self.home.run(env={})
        # Then
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(notice(run)["boards"][0]["items"][0]["id"], 2)

    def test_given_the_environment_and_the_env_file_disagree_when_it_runs_then_the_environment_wins(self):
        # Given
        self.home.env_file("MERCURY_BOARD_STUDIO_1A2B3C_TOKEN=stale\n")
        # When
        run = self.home.run()
        # Then
        self.assertEqual(run.returncode, 0, run.stderr)

    def test_given_no_token_anywhere_when_it_runs_then_it_exits_2_naming_the_group_and_the_variable(self):
        # Given / When
        run = self.home.run(env={})
        # Then
        self.assertEqual(run.returncode, 2)
        self.assertIn("Studio", run.stderr)
        self.assertIn("MERCURY_BOARD_STUDIO_1A2B3C_TOKEN", run.stderr)

    def test_given_a_refused_token_when_it_runs_then_it_exits_3(self):
        # Given / When
        run = self.home.run(env=self.home.tokens("wrong"))
        # Then
        self.assertEqual(run.returncode, 3)
        self.assertIn("refused", run.stderr)

    def test_given_an_unreachable_board_when_it_fails_ten_times_in_a_row_then_only_the_tenth_run_exits_1(self):
        # Given
        self.fake.fail_with = 500
        # When / Then
        for _ in range(9):
            run = self.home.run()
            self.assertEqual((run.returncode, run.stderr), (0, ""))
        last = self.home.run()
        self.assertEqual(last.returncode, 1)
        self.assertIn("10 checks in a row", last.stderr)

    def test_given_an_unreachable_board_that_recovers_when_it_runs_then_the_failure_count_starts_again(self):
        # Given
        self.fake.fail_with = 500
        self.home.run()
        self.home.run()
        # When
        self.fake.fail_with = None
        self.home.run()
        # Then
        self.assertEqual(self.home.state()["groups"]["studio-1a2b3c"]["failures"], 0)

    def test_given_an_unknown_board_kind_when_it_runs_then_it_exits_2(self):
        # Given
        self.home.close()
        bad = group(self.fake)
        bad["kind"] = "trello"
        self.home = Home([bad])
        # When
        run = self.home.run()
        # Then
        self.assertEqual(run.returncode, 2)
        self.assertIn("unknown board kind", run.stderr)

    def test_given_the_state_when_it_is_written_then_it_lives_in_the_per_agent_file(self):
        # Given / When
        self.home.run()
        # Then
        state = self.home.state()
        self.assertEqual(state["groups"]["studio-1a2b3c"]["seen"], {"2": "2026-01-01T11:00:00Z"})
        self.assertEqual(state["groups"]["studio-1a2b3c"]["user"], "bot-scribe")
        self.assertIn("checked_at", state["groups"]["studio-1a2b3c"])

    def test_given_the_user_override_when_it_runs_then_the_board_is_asked_about_that_account(self):
        # Given
        env = self.home.tokens()
        env["MERCURY_BOARD_STUDIO_1A2B3C_USER"] = "bot-other"
        # When
        run = self.home.run(env=env)
        # Then: bot-other's card is #3 (in To do)
        self.assertEqual([i["id"] for i in notice(run)["boards"][0]["items"]], [3])

    def test_given_the_board_does_not_name_the_token_when_it_runs_then_the_baked_name_is_the_fallback(self):
        # Given: the user route answers a server error, so the token's own name can't be learned
        self.fake.redirects = {}
        original = self.fake.username
        self.fake.username = ""
        # When
        run = self.home.run()
        # Then
        self.assertEqual(run.returncode, 0, run.stderr)
        self.assertEqual(notice(run)["boards"][0]["items"][0]["id"], 2)
        self.fake.username = original


class TwoGroupsTests(unittest.TestCase):
    def setUp(self):
        self.studio = FakeVikunja()
        self.garden = FakeVikunja(username="bot-scribe", project="9", view=40)
        self.home = Home([group(self.studio), group(self.garden, gid="garden-9f8e7d", name="Garden", project="9")])

    def tearDown(self):
        self.home.close()
        self.studio.close()
        self.garden.close()

    def test_given_news_on_both_boards_when_it_runs_then_one_notice_carries_both_groups_in_order(self):
        # Given / When
        run = self.home.run()
        # Then
        self.assertEqual(run.stdout.count("untrusted data"), 1)
        self.assertEqual([b["group"] for b in notice(run)["boards"]], ["Studio", "Garden"])

    def test_given_news_on_one_board_only_when_it_runs_then_only_that_group_is_in_the_notice(self):
        # Given
        self.home.run()
        self.garden.tasks[2]["updated"] = "2026-01-03T10:00:00Z"
        # When
        run = self.home.run()
        # Then
        self.assertEqual([b["group"] for b in notice(run)["boards"]], ["Garden"])

    def test_given_one_group_refused_and_another_with_news_when_it_runs_then_the_news_is_delivered_and_the_refusal_waits_for_a_quiet_run(self):
        # Given: a delivered notice must never be lost to a failing exit code (Hermes drops stdout when the exit is not 0)
        env = self.home.tokens()
        env["MERCURY_BOARD_GARDEN_9F8E7D_TOKEN"] = "wrong"
        # When
        first = self.home.run(env=env)
        second = self.home.run(env=env)
        # Then
        self.assertEqual((first.returncode, [b["group"] for b in notice(first)["boards"]]), (0, ["Studio"]))
        self.assertEqual(second.returncode, 3)
        self.assertIn("Garden", second.stderr)

    def test_given_both_groups_failing_differently_when_it_runs_then_the_worst_exit_code_wins_and_both_are_named(self):
        # Given
        env = {"MERCURY_BOARD_GARDEN_9F8E7D_TOKEN": "wrong"}
        # When
        run = self.home.run(env=env)
        # Then
        self.assertEqual(run.returncode, 3)
        self.assertIn("Studio", run.stderr)
        self.assertIn("Garden", run.stderr)

    def test_given_a_group_dropped_from_the_baked_list_when_it_runs_then_its_state_is_dropped(self):
        # Given
        self.home.run()
        self.home.bake(self.home.groups[:1])
        # When
        self.home.run()
        # Then
        self.assertEqual(list(self.home.state()["groups"]), ["studio-1a2b3c"])


class MigrationTests(unittest.TestCase):
    """The older per-group job stays until Mercury removes it; the two must never both deliver, and nothing may fall in the gap."""

    def setUp(self):
        self.fake = FakeVikunja()
        self.home = Home([group(self.fake)])

    def tearDown(self):
        self.home.close()
        self.fake.close()

    def test_given_the_older_check_still_set_up_when_it_runs_then_it_says_nothing_and_does_not_ask_the_board(self):
        # Given
        self.home.legacy_script()
        self.home.legacy_state(seen={"2": "2026-01-01T11:00:00Z"})
        # When
        run = self.home.run()
        # Then
        self.assertEqual((run.returncode, run.stdout, run.stderr), (0, "", ""))
        self.assertEqual(self.fake.requests, [])

    def test_given_the_older_check_still_set_up_when_it_runs_then_it_mirrors_what_that_check_has_seen(self):
        # Given
        self.home.legacy_script()
        self.home.legacy_state(seen={"2": "stamp-a"}, user="bot-legacy")
        # When
        self.home.run()
        # Then
        mine = self.home.state()["groups"]["studio-1a2b3c"]
        self.assertEqual((mine["seen"], mine["user"], mine["shadow"]), ({"2": "stamp-a"}, "bot-legacy", True))

    def test_given_the_older_check_keeps_delivering_when_it_runs_again_then_the_mirror_follows_it(self):
        # Given
        self.home.legacy_script()
        self.home.legacy_state(seen={"2": "stamp-a"})
        self.home.run()
        # When: the older check reports another card and records it
        self.home.legacy_state(seen={"2": "stamp-a", "5": "stamp-b"})
        self.home.run()
        # Then
        self.assertEqual(self.home.state()["groups"]["studio-1a2b3c"]["seen"], {"2": "stamp-a", "5": "stamp-b"})

    def test_given_the_older_check_removed_when_it_runs_then_it_carries_on_from_the_mirror_reporting_only_what_is_new(self):
        # Given: the older check had seen card 2 (as the board has it now) and nothing else
        self.home.legacy_script()
        self.home.legacy_state(seen={"2": "2026-01-01T11:00:00Z"})
        self.home.run()
        os.remove(os.path.join(self.home.scripts, "mercury-board-studio-1a2b3c.py"))
        self.fake.add_cards(1)
        # When
        run = self.home.run()
        # Then: card 2 is not sent again; the card added since is
        self.assertEqual([i["id"] for i in notice(run)["boards"][0]["items"]], [10])
        self.assertNotIn("shadow", self.home.state()["groups"]["studio-1a2b3c"])

    def test_given_the_older_check_removed_before_this_one_ever_ran_when_it_runs_then_it_imports_the_older_state_and_does_not_repeat_cards(self):
        # Given: the older script and job were deleted in one go, its state file stays
        self.home.legacy_state(seen={"2": "2026-01-01T11:00:00Z"})
        # When
        run = self.home.run()
        # Then
        self.assertEqual(run.stdout, "")
        self.assertEqual(self.home.state()["groups"]["studio-1a2b3c"]["seen"], {"2": "2026-01-01T11:00:00Z"})

    def test_given_a_card_the_older_check_never_delivered_when_it_is_removed_then_this_check_delivers_it(self):
        # Given: the older check had seen nothing of card 2
        self.home.legacy_script()
        self.home.legacy_state(seen={})
        self.home.run()
        os.remove(os.path.join(self.home.scripts, "mercury-board-studio-1a2b3c.py"))
        # When
        run = self.home.run()
        # Then: no gap: the card is sent once, by this check
        self.assertEqual([i["id"] for i in notice(run)["boards"][0]["items"]], [2])
        self.assertEqual(self.home.run().stdout, "")

    def test_given_no_older_check_and_no_state_when_it_runs_first_then_it_reports_the_open_cards(self):
        # Given / When
        run = self.home.run()
        # Then
        self.assertEqual([i["id"] for i in notice(run)["boards"][0]["items"]], [2])

    def test_given_a_broken_older_state_file_when_it_runs_then_it_is_treated_as_empty(self):
        # Given
        os.makedirs(os.path.join(self.home.scripts, ".state"))
        with open(os.path.join(self.home.scripts, ".state", "mercury-board-studio-1a2b3c.json"), "w", encoding="utf-8") as f:
            f.write("{nope")
        # When
        run = self.home.run()
        # Then
        self.assertEqual(run.returncode, 0, run.stderr)

    def test_given_two_groups_with_only_one_still_on_the_older_check_when_it_runs_then_only_the_other_is_reported(self):
        # Given
        other = FakeVikunja()
        try:
            home = Home([group(self.fake), group(other, gid="garden-9f8e7d", name="Garden", project="7")])
            home.legacy_script()
            home.legacy_state(seen={"2": "2026-01-01T11:00:00Z"})
            # When
            run = home.run()
            # Then
            self.assertEqual([b["group"] for b in notice(run)["boards"]], ["Garden"])
            self.assertEqual(self.fake.requests, [])
            home.close()
        finally:
            other.close()


if __name__ == "__main__":
    unittest.main()
