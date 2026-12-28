"""agent_message's reply routing: the ledger of sent messages, the wake-turn hook that starts the reply keeper when an
answer stayed behind, and the keeper's own reading of that answer."""

import json
import shlex
import unittest

from .support import Store
from .test_agent_message import GROUP, FakeHermes

from mercury import agent_message, reply_keeper

PEER_LEFT = ("Peer 'box' has its Bot Chat open, so the message went into that chat (session 2026_bc_77) and is answered "
             "there. The reply cannot come back on this call. Do NOT resend.")


def notice(process_id, output, code=0):
    return ("[IMPORTANT: Background process %s completed normally (exit code %d).\nCommand: python3 dm_delivery.py "
            "--run-delivery stdin dm.txt hermes -p default peer dm box/painter\nOutput:\n%s\n]" % (process_id, code, output))


class KeeperHermes(FakeHermes):
    def __init__(self, started=None, **kw):
        super().__init__(**kw)
        self.started = []
        self.answer = started if started is not None else {"session_id": "proc_keeper1", "status": "started"}
        self.hermes_dir = "/opt/hermes"

    def terminal_tool(self, command, **kw):
        self.started.append((command, kw))
        if isinstance(self.answer, Exception):
            raise self.answer
        return json.dumps(self.answer)


class RoutingCase(unittest.TestCase):
    def setUp(self):
        self.store = Store()
        self.store.add("studio-1a2b3c", "scribe", rules="Be kind.", name="Studio")
        self.store.group_md("studio-1a2b3c", GROUP)
        self.hermes = KeeperHermes()
        self.tool = agent_message.Tool(lambda: self.store.root, lambda: "scribe", lambda: self.hermes)
        self.keeper = agent_message.Keeper(self.tool, lambda: self.hermes, script="/x/reply_keeper.py")

    def tearDown(self):
        self.store.close()

    def send(self, **args):
        return json.loads(self.tool.send(args, task_id="task-1", session_id="sess-9"))


class LedgerTests(RoutingCase):
    def test_given_a_peer_member_when_sent_with_a_reply_expected_then_the_ledger_keeps_the_runner_and_its_ref(self):
        # Given / When
        self.send(target="box/painter", message="check")
        # Then
        row = self.tool.ledger.read()[0]
        self.assertEqual((row["kind"], row["process_id"], row["delivery_id"], row["peer"], row["agent"], row["session_id"]),
                         ("peer", "proc_abc", "d1", "box", "painter", "sess-9"))
        self.assertRegex(row["ref"], r"^am-[0-9a-f]{8}$")

    def test_given_a_local_member_when_sent_then_the_ledger_keeps_that_members_home(self):
        # Given / When
        self.send(target="tower/helper", message="check")
        # Then
        row = self.tool.ledger.read()[0]
        self.assertEqual(row["kind"], "local")
        self.assertTrue(row["home"].endswith("/profiles/helper"))

    def test_given_a_notify_only_message_when_sent_then_nothing_is_kept(self):
        # Given / When
        self.send(target="box/painter", message="fyi", expects_reply=False)
        # Then
        self.assertEqual(self.tool.ledger.read(), [])

    def test_given_a_refused_delivery_when_sent_then_nothing_is_kept(self):
        # Given
        self.hermes.ack = {"error": "limit reached"}
        # When
        self.send(target="box/painter", message="check")
        # Then
        self.assertEqual(self.tool.ledger.read(), [])

    def test_given_a_message_when_sent_then_the_ref_rides_in_the_text_but_not_in_the_guards_digest(self):
        # Given / When
        self.send(target="box/painter", message="check")
        # Then
        call, ref = self.hermes.calls[0], self.tool.ledger.read()[0]["ref"]
        self.assertTrue(call["content"].endswith("\n\n(ref %s)" % ref))
        self.assertNotIn(ref, call["body"])

    def test_given_rows_older_than_the_keep_window_when_a_new_one_is_added_then_they_are_dropped(self):
        # Given
        self.tool.ledger.add({"process_id": "old", "sent_at": 1})
        # When
        self.send(target="box/painter", message="check")
        # Then
        self.assertEqual([r["process_id"] for r in self.tool.ledger.read()], ["proc_abc"])


class KeeperTests(RoutingCase):
    def test_given_a_peer_that_kept_the_message_when_its_notice_wakes_the_chat_then_the_keeper_starts_from_this_turn(self):
        # Given
        self.send(target="box/painter", message="check")
        ref = self.tool.ledger.read()[0]["ref"]
        # When
        answer = self.keeper(session_id="sess-9", task_id="task-2", user_message=notice("proc_abc", PEER_LEFT))
        # Then
        command, kw = self.hermes.started[0]
        argv = shlex.split(command)
        self.assertEqual(argv[1:3], ["/x/reply_keeper.py", "peer"])
        self.assertEqual(argv[argv.index("--session") + 1], "2026_bc_77")
        self.assertEqual(argv[argv.index("--ref") + 1], ref)
        self.assertEqual(argv[argv.index("--hermes") + 1], "/opt/hermes")
        self.assertEqual((kw["background"], kw["notify_on_complete"], kw["task_id"], kw["_completion_output_chars"]),
                         (True, True, "task-2", 300))
        self.assertIn("will wake this chat", answer["context"])
        self.assertEqual(self.tool.ledger.read()[0]["keeper"], "proc_keeper1")

    def test_given_a_notice_for_a_process_agent_message_did_not_start_when_it_wakes_the_chat_then_nothing_starts(self):
        # Given / When
        answer = self.keeper(task_id="t", user_message=notice("proc_other", PEER_LEFT))
        # Then
        self.assertIsNone(answer)
        self.assertEqual(self.hermes.started, [])

    def test_given_a_peer_that_answered_on_the_call_when_its_notice_wakes_the_chat_then_nothing_starts(self):
        # Given
        self.send(target="box/painter", message="check")
        # When
        answer = self.keeper(task_id="t", user_message=notice("proc_abc", "All green."))
        # Then
        self.assertIsNone(answer)
        self.assertEqual(self.hermes.started, [])

    def test_given_the_keeper_already_started_when_the_same_notice_is_read_again_then_no_second_keeper_starts(self):
        # Given
        self.send(target="box/painter", message="check")
        self.keeper(task_id="t", user_message=notice("proc_abc", PEER_LEFT))
        # When
        answer = self.keeper(task_id="t", user_message=notice("proc_abc", PEER_LEFT))
        # Then
        self.assertIsNone(answer)
        self.assertEqual(len(self.hermes.started), 1)

    def test_given_a_batch_where_another_process_kept_its_message_when_read_then_ours_starts_nothing(self):
        # Given
        self.send(target="box/painter", message="check")
        batch = notice("proc_abc", "All green.") + "\n\n" + notice("proc_zzz", PEER_LEFT)
        # When
        answer = self.keeper(task_id="t", user_message=batch)
        # Then
        self.assertIsNone(answer)
        self.assertEqual(self.hermes.started, [])

    def test_given_an_earlier_block_that_only_mentions_our_process_when_read_then_our_own_block_decides(self):
        # Given
        self.send(target="box/painter", message="check")
        batch = notice("proc_zzz", "about proc_abc: " + PEER_LEFT) + "\n\n" + notice("proc_abc", "All green.")
        # When
        answer = self.keeper(task_id="t", user_message=batch)
        # Then
        self.assertIsNone(answer)

    def test_given_a_peer_reply_that_mentions_a_session_when_read_then_nothing_starts(self):
        # Given
        self.send(target="box/painter", message="check")
        # When
        answer = self.keeper(task_id="t", user_message=notice("proc_abc", "Done (session 2026_x) and pushed."))
        # Then
        self.assertIsNone(answer)

    def test_given_a_pending_receipt_for_another_delivery_when_read_then_nothing_starts(self):
        # Given
        self.send(target="tower/helper", message="check")
        pending = json.dumps({"status": "claimed", "delivery_id": "other"})
        # When
        answer = self.keeper(task_id="t", user_message=notice("proc_abc", pending))
        # Then
        self.assertIsNone(answer)

    def test_given_the_keeper_cannot_start_when_the_notice_is_read_then_the_model_is_told_the_answer_stays_there(self):
        # Given
        self.send(target="box/painter", message="check")
        self.hermes.answer = RuntimeError("spawn refused")
        # When
        answer = self.keeper(task_id="t", user_message=notice("proc_abc", PEER_LEFT))
        # Then
        self.assertIn("will NOT come back here", answer["context"])
        self.assertEqual(self.tool.ledger.read()[0]["keeper"], "failed")

    def test_given_a_local_member_still_answering_past_the_runners_wait_when_read_then_a_local_keeper_starts(self):
        # Given
        self.send(target="tower/helper", message="check")
        pending = json.dumps({"outcome": "@helper has not answered yet.", "status": "claimed", "delivery_id": "d1",
                              "detail": "Delivery remains pending or its outcome is unknown. Do not resend; receipt is retained."})
        # When
        answer = self.keeper(task_id="t", user_message=notice("proc_abc", pending))
        # Then
        argv = shlex.split(self.hermes.started[0][0])
        self.assertEqual(argv[2], "local")
        self.assertTrue(argv[argv.index("--home") + 1].endswith("/profiles/helper"))
        self.assertEqual(argv[argv.index("--delivery") + 1], "d1")
        self.assertIn("will wake this chat", answer["context"])

    def test_given_a_local_member_that_answered_when_read_then_nothing_starts(self):
        # Given
        self.send(target="tower/helper", message="check")
        settled = json.dumps({"outcome": "@helper answered.", "reply": "done", "status": "settled", "delivery_id": "d1"})
        # When
        answer = self.keeper(task_id="t", user_message=notice("proc_abc", settled))
        # Then
        self.assertIsNone(answer)

    def test_given_hermes_without_the_pieces_when_a_kept_notice_is_read_then_the_model_is_told_it_stays_there(self):
        # Given
        self.send(target="box/painter", message="check")
        keeper = agent_message.Keeper(self.tool, lambda: None, script="/x/reply_keeper.py")
        # When
        answer = keeper(task_id="t", user_message=notice("proc_abc", PEER_LEFT))
        # Then
        self.assertIn("will NOT come back here", answer["context"])


def row(i, role, content="", finish=None, tools=None):
    return {"id": i, "role": role, "content": content, "finish_reason": finish, "tool_calls": tools}


class FinalAnswerTests(unittest.TestCase):
    def test_given_no_row_carrying_the_ref_when_read_then_it_is_not_done(self):
        # Given / When / Then
        self.assertEqual(reply_keeper.final_answer([row(1, "user", "hi"), row(2, "assistant", "yo", "stop")], "am-1", {}), (False, None))

    def test_given_a_later_user_row_when_read_then_the_turn_is_done_with_its_last_answer(self):
        # Given
        rows = [row(1, "user", "ask (ref am-1)"), row(2, "assistant", "", None, [{"id": "c"}]), row(3, "tool", "x"),
                row(4, "assistant", "first", "stop"), row(5, "assistant", "final", "stop"), row(6, "user", "next")]
        # When / Then
        self.assertEqual(reply_keeper.final_answer(rows, "am-1", {}), (True, "final"))

    def test_given_a_finished_answer_last_when_read_twice_unchanged_then_only_the_second_read_is_done(self):
        # Given
        rows, seen = [row(1, "user", "ask (ref am-1)"), row(2, "assistant", "PONG", "stop")], {}
        # When
        first, second = reply_keeper.final_answer(rows, "am-1", seen), reply_keeper.final_answer(rows, "am-1", seen)
        # Then
        self.assertEqual((first, second), ((False, None), (True, "PONG")))

    def test_given_the_turn_still_calling_tools_when_read_then_it_is_not_done(self):
        # Given
        rows, seen = [row(1, "user", "ask (ref am-1)"), row(2, "assistant", "working", None, [{"id": "c"}])], {}
        # When
        reply_keeper.final_answer(rows, "am-1", seen)
        # Then
        self.assertEqual(reply_keeper.final_answer(rows, "am-1", seen), (False, None))

    def test_given_a_last_answer_cut_off_by_length_when_read_twice_then_it_is_not_done(self):
        # Given
        rows, seen = [row(1, "user", "ask (ref am-1)"), row(2, "assistant", "partial", "length")], {}
        # When
        reply_keeper.final_answer(rows, "am-1", seen)
        # Then
        self.assertEqual(reply_keeper.final_answer(rows, "am-1", seen), (False, None))

    def test_given_a_tool_result_after_an_earlier_answer_when_read_twice_then_the_turn_is_not_done(self):
        # Given
        rows = [row(1, "user", "ask (ref am-1)"), row(2, "assistant", "looking", "stop"),
                row(3, "assistant", "", None, [{"id": "c"}]), row(4, "tool", "x")]
        seen = {}
        # When
        reply_keeper.final_answer(rows, "am-1", seen)
        # Then
        self.assertEqual(reply_keeper.final_answer(rows, "am-1", seen), (False, None))

    def test_given_a_turn_closed_with_no_answer_when_read_then_it_is_done_with_an_empty_answer(self):
        # Given
        rows = [row(1, "user", "ask (ref am-1)"), row(2, "assistant", "", None, [{"id": "c"}]), row(3, "user", "next")]
        # When / Then
        self.assertEqual(reply_keeper.final_answer(rows, "am-1", {}), (True, ""))


class Clock:
    def __init__(self):
        self.now = 0.0

    def __call__(self):
        return self.now

    def sleep(self, seconds):
        self.now += seconds


class WatchTests(unittest.TestCase):
    def watch(self, fetch, budget=100):
        clock = Clock()
        return reply_keeper.watch(fetch, "am-1", "@painter on peer 'box'", budget, 10, sleep=clock.sleep, clock=clock)

    def test_given_the_answer_appears_when_watched_then_it_is_printed_as_settled(self):
        # Given
        rows = [row(1, "user", "ask (ref am-1)"), row(2, "assistant", "PONG", "stop"), row(3, "user", "next")]
        # When
        code, out = self.watch(lambda: rows)
        # Then
        self.assertEqual(code, 0)
        self.assertEqual((out["status"], out["reply"], out["outcome"]), ("settled", "PONG", "@painter on peer 'box' answered."))

    def test_given_the_answer_is_a_silence_marker_when_watched_then_it_says_no_answer_came_in_the_reply(self):
        # Given
        rows = [row(1, "user", "ask (ref am-1)"), row(2, "assistant", "NO_REPLY", "stop"), row(3, "user", "next")]
        # When
        code, out = self.watch(lambda: rows)
        # Then
        self.assertEqual((code, out["status"], out["reply"]), (0, "settled", ""))
        self.assertIn("finished without an answer", out["outcome"])

    def test_given_no_answer_within_the_budget_when_watched_then_it_fails_and_says_why(self):
        # Given / When
        code, out = self.watch(lambda: [row(1, "user", "ask (ref am-1)")], budget=50)
        # Then
        self.assertEqual((code, out["status"]), (1, "failed"))
        self.assertIn("stopped waiting", out["error"])

    def test_given_the_peer_keeps_failing_when_watched_then_it_gives_up_with_the_error(self):
        # Given
        def fetch():
            raise OSError("connection refused")
        # When
        code, out = self.watch(fetch, budget=10 ** 6)
        # Then
        self.assertEqual(code, 1)
        self.assertIn("connection refused", out["error"])

    def test_given_one_failed_read_then_the_answer_when_watched_then_the_answer_still_comes(self):
        # Given
        reads = [OSError("blip"), [row(1, "user", "ask (ref am-1)"), row(2, "assistant", "ok", "stop"), row(3, "user", "n")]]

        def fetch():
            item = reads.pop(0)
            if isinstance(item, Exception):
                raise item
            return item
        # When
        code, out = self.watch(fetch)
        # Then
        self.assertEqual((code, out["reply"]), (0, "ok"))

    def test_given_failures_that_never_run_long_in_a_row_when_watched_then_it_keeps_waiting(self):
        # Given
        waiting = [row(1, "user", "ask (ref am-1)")]
        done = waiting + [row(2, "assistant", "ok", "stop"), row(3, "user", "n")]
        burst = [OSError("blip")] * (reply_keeper.MAX_FAILURES - 1)
        reads = burst + [waiting] + burst + [done]

        def fetch():
            item = reads.pop(0)
            if isinstance(item, Exception):
                raise item
            return item
        # When
        code, out = self.watch(fetch, budget=10 ** 6)
        # Then
        self.assertEqual((code, out["reply"]), (0, "ok"))


class WatchLocalTests(unittest.TestCase):
    def watch(self, records, budget=100):
        clock, items = Clock(), list(records)
        return reply_keeper.watch_local(lambda: items.pop(0) if len(items) > 1 else items[0], "@helper", budget, 10,
                                        sleep=clock.sleep, clock=clock)

    def test_given_the_receipt_settles_when_watched_then_the_reply_is_printed(self):
        # Given / When
        code, out = self.watch([{"status": "claimed"}, {"status": "settled", "reply": "done"}])
        # Then
        self.assertEqual((code, out["status"], out["reply"], out["outcome"]), (0, "settled", "done", "@helper answered."))

    def test_given_the_receipt_fails_when_watched_then_the_failure_is_printed(self):
        # Given / When
        code, out = self.watch([{"status": "failed", "error": "no credentials", "reason": "auth"}])
        # Then
        self.assertEqual((code, out["status"], out["error"]), (1, "failed", "no credentials"))

    def test_given_the_receipt_stays_pending_when_the_budget_lapses_then_it_fails_and_says_why(self):
        # Given / When
        code, out = self.watch([{"status": "claimed"}], budget=30)
        # Then
        self.assertEqual((code, out["status"]), (1, "failed"))
        self.assertIn("stopped waiting", out["error"])


if __name__ == "__main__":
    unittest.main()
