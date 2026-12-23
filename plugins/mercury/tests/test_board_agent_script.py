"""The per-agent board check script (src/Mercury.Core/Groups/Board/board_watch.py): one run covers every group the agent is in and
prints one combined notice, or nothing. Mercury bakes the groups in; the tests bake them the same way and run the script as Hermes does."""

import datetime
import json
import os
import stat
import subprocess
import sys
import tempfile
import time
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


def claims_module():
    from mercury import claims  # the plugin's side of the contract: the same keys and folders
    return claims


class ClaimTests(unittest.TestCase):
    """A card another chat of this agent works on (the plugin's claims file in the profile home) is never handed to the Bot Chat."""

    def setUp(self):
        self.fake = FakeVikunja()
        self.home = Home([group(self.fake)])
        self.claims = claims_module()

    def tearDown(self):
        self.home.close()
        self.fake.close()

    def now(self, **delta):
        return (datetime.datetime.now(datetime.timezone.utc) + datetime.timedelta(**delta)).isoformat(timespec="seconds")

    def claim(self, card, session="s-work", title="Fix the login", at=None, url=None):
        path = self.claims.claims_path(self.home.home)
        data = {}
        if os.path.exists(path):
            with open(path, encoding="utf-8") as f:
                data = json.load(f)
        data[self.claims.claim_key(url or self.fake.url, card)] = {"session": session, "at": at or self.now(), "title": title}
        self.write_claims(data)

    def write_claims(self, data):
        path = self.claims.claims_path(self.home.home)
        os.makedirs(os.path.dirname(path), exist_ok=True)
        with open(path, "w", encoding="utf-8") as f:
            f.write(data if isinstance(data, str) else json.dumps(data))

    def comment(self, author="someone"):
        self.fake.tasks[2]["updated"] = "2026-01-03T10:00:00Z"
        self.fake.comment_rows = {2: [{"id": 1, "comment": "<p>Please look</p>", "created": "2026-01-03T09:59:00Z", "author": {"username": author}}]}

    def notes(self, session="s-work"):
        folder = self.claims.notes_dir(self.home.home, session)
        if not os.path.isdir(folder):
            return []
        found = []
        for name in sorted(os.listdir(folder)):
            with open(os.path.join(folder, name), encoding="utf-8") as f:
                found.append(json.load(f))
        return found

    def test_given_a_new_card_another_chat_works_on_when_it_runs_then_it_is_not_reported_but_remembered(self):
        # Given: the agent made card 2 and assigned it to itself in an ordinary chat, which touched it
        self.claim(2)
        # When
        first = self.home.run()
        os.remove(self.claims.claims_path(self.home.home))
        second = self.home.run()
        # Then: never reported, not even once the claim is gone
        self.assertEqual((first.returncode, first.stdout, first.stderr), (0, "", ""))
        self.assertEqual(second.stdout, "")
        self.assertEqual(self.home.state()["groups"]["studio-1a2b3c"]["seen"], {"2": "2026-01-01T11:00:00Z"})

    def test_given_a_changed_card_another_chat_works_on_when_it_runs_then_it_is_not_reported_but_remembered(self):
        # Given
        self.home.run()
        self.claim(2)
        self.fake.tasks[2]["updated"] = "2026-01-03T10:00:00Z"
        # When
        run = self.home.run()
        # Then
        self.assertEqual(run.stdout, "")
        self.assertEqual(self.home.state()["groups"]["studio-1a2b3c"]["seen"], {"2": "2026-01-03T10:00:00Z"})

    def test_given_a_comment_by_someone_else_on_a_card_another_chat_works_on_when_it_runs_then_it_is_marked_and_routed_to_that_chat(self):
        # Given
        self.home.run()
        at = self.now(minutes=-10)
        self.claim(2, at=at)
        self.comment()
        # When
        run = self.home.run()
        # Then: the Bot Chat sees it marked, and the working chat gets a note (no card text in it)
        item = notice(run)["boards"][0]["items"][0]
        self.assertEqual((item["kind"], item["claimed_by"]), ("comment", {"chat": "Fix the login", "at": at}))
        self.assertIn("claimed_by", run.stdout.split("\n\n", 1)[1])
        self.assertIn("don't start it here", run.stdout)
        notes = self.notes()
        self.assertEqual([(n["card"], n["url"], n["author"], n["group"]) for n in notes], [(2, self.fake.url + "/tasks/2", "someone", "Studio")])
        self.assertNotIn("Please look", json.dumps(notes))

    def test_given_a_routed_note_when_the_working_chat_takes_its_next_turn_then_the_plugin_tells_it_once(self):
        # Given
        self.home.run()
        self.claim(2)
        self.comment()
        self.home.run()
        hook = self.claims.Notes(lambda: self.home.home)
        # When
        first, second = hook(session_id="s-work"), hook(session_id="s-work")
        # Then
        self.assertIn(self.fake.url + "/tasks/2", first["context"])
        self.assertIsNone(second)

    def test_given_a_card_claimed_by_a_chat_with_no_title_when_a_comment_comes_then_the_mark_names_the_session(self):
        # Given
        self.home.run()
        self.claim(2, title="")
        self.comment()
        # When
        run = self.home.run()
        # Then
        self.assertEqual(notice(run)["boards"][0]["items"][0]["claimed_by"]["chat"], "s-work")

    def test_given_a_card_the_bot_chat_itself_works_on_when_a_comment_comes_then_it_is_reported_as_before(self):
        # Given: the Bot Chat is where this notice goes, so it is the working chat
        self.home.run()
        self.claim(2, session="s-bot", title="Bot Chat")
        self.comment()
        # When
        run = self.home.run()
        # Then
        item = notice(run)["boards"][0]["items"][0]
        self.assertEqual(item["kind"], "comment")
        self.assertNotIn("claimed_by", item)
        self.assertNotIn("claimed_by", run.stdout.split("\n\n", 1)[1])
        self.assertEqual(self.notes("s-bot"), [])

    def test_given_the_agents_own_comment_on_a_claimed_card_when_it_runs_then_it_stays_quiet(self):
        # Given
        self.home.run()
        self.claim(2)
        self.comment(author="bot-scribe")
        # When
        run = self.home.run()
        # Then
        self.assertEqual(run.stdout, "")
        self.assertEqual(self.notes(), [])

    def test_given_a_claim_older_than_two_hours_when_it_runs_then_the_card_is_reported_as_before(self):
        # Given
        self.claim(2, at=self.now(hours=-2, minutes=-1))
        # When
        run = self.home.run()
        # Then
        self.assertEqual([(i["id"], i["kind"]) for i in notice(run)["boards"][0]["items"]], [(2, "assigned")])

    def test_given_a_claim_stamped_far_ahead_of_the_clock_when_it_runs_then_it_does_not_count(self):
        # Given
        self.claim(2, at=self.now(hours=3))
        # When
        run = self.home.run()
        # Then
        self.assertEqual([i["id"] for i in notice(run)["boards"][0]["items"]], [2])

    def test_given_a_claim_on_another_board_when_it_runs_then_this_boards_card_is_reported(self):
        # Given
        self.claim(2, url="https://elsewhere.example")
        # When
        run = self.home.run()
        # Then
        self.assertEqual([i["id"] for i in notice(run)["boards"][0]["items"]], [2])

    def test_given_no_claims_file_when_it_runs_then_it_reports_as_before_and_the_footer_warns_about_other_chats(self):
        # Given / When
        run = self.home.run()
        # Then
        self.assertEqual([i["id"] for i in notice(run)["boards"][0]["items"]], [2])
        self.assertIn("If you are already working on one of these cards in another chat, don't start it again here.", run.stdout)
        self.assertNotIn("claimed_by", run.stdout)

    def test_given_a_broken_claims_file_when_it_runs_then_it_reports_as_before(self):
        for broken in ("{nope", "[1, 2]", json.dumps({self.claims.claim_key(self.fake.url, 2): "nope"}),
                       json.dumps({self.claims.claim_key(self.fake.url, 2): {"session": "s", "at": "yesterday"}}),
                       json.dumps({self.claims.claim_key(self.fake.url, 2): {"session": "s", "at": "2026-12-23T12:00:00"}})):
            with self.subTest(broken=broken):
                # Given
                self.home.close()
                self.home = Home([group(self.fake)])
                self.write_claims(broken)
                # When
                run = self.home.run()
                # Then
                self.assertEqual(run.returncode, 0, run.stderr)
                self.assertEqual([i["id"] for i in notice(run)["boards"][0]["items"]], [2])

    def test_given_a_claim_with_no_session_when_a_comment_comes_then_it_counts_as_no_claim(self):
        # Given: the plugin always names the chat; a claim without one is malformed
        self.home.run()
        self.write_claims({self.claims.claim_key(self.fake.url, 2): {"at": self.now(), "title": "Fix"}})
        self.comment()
        # When
        run = self.home.run()
        # Then
        self.assertNotIn("claimed_by", notice(run)["boards"][0]["items"][0])
        self.assertFalse(os.path.isdir(os.path.join(self.home.home, "mercury", "board-notes")))

    def test_given_old_notes_nobody_took_when_a_new_note_is_written_then_notes_older_than_two_days_are_removed(self):
        # Given
        stale_dir = self.claims.notes_dir(self.home.home, "s-gone")
        empty_dir = self.claims.notes_dir(self.home.home, "s-left")
        os.makedirs(stale_dir)
        os.makedirs(empty_dir)
        stale = os.path.join(stale_dir, "old.json")
        fresh = os.path.join(stale_dir, "fresh.json")
        lone = os.path.join(empty_dir, "old.json")
        for path in (stale, fresh, lone):
            with open(path, "w", encoding="utf-8") as f:
                f.write("{}")
        old = time.time() - 2 * 86400 - 60
        os.utime(stale, (old, old))
        os.utime(lone, (old, old))
        self.home.run()
        self.claim(2)
        self.comment()
        # When
        self.home.run()
        # Then: a folder left empty goes too
        self.assertEqual(os.listdir(stale_dir), ["fresh.json"])
        self.assertFalse(os.path.exists(empty_dir))
        self.assertEqual(len(self.notes()), 1)

    def test_given_the_plugin_and_the_script_when_they_key_a_claim_then_both_normalize_the_board_address_alike(self):
        # Given: the rendered script loaded as a module (it runs nothing on import)
        import importlib.util
        spec = importlib.util.spec_from_file_location("rendered_board_watch", self.home.path)
        script = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(script)
        # When / Then
        for url in ("HTTPS://Board.Example/", "https://board.example/vikunja/", "http://10.0.0.5:3456", "board.example/"):
            self.assertEqual(script.claim_key(url, 7), self.claims.claim_key(url, 7), url)
            self.assertEqual(script.notes_dir("s-1").split(os.sep)[-1], self.claims.notes_dir("x", "s-1").split(os.sep)[-1])

    def test_given_a_note_when_written_then_it_is_owner_only(self):
        # Given
        self.home.run()
        self.claim(2)
        self.comment()
        # When
        self.home.run()
        # Then
        folder = self.claims.notes_dir(self.home.home, "s-work")
        name = os.listdir(folder)[0]
        if os.name == "posix":
            self.assertEqual(stat.S_IMODE(os.stat(os.path.join(folder, name)).st_mode), 0o600)
        self.assertTrue(name.endswith(".json"))


if __name__ == "__main__":
    unittest.main()
