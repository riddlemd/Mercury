import json
import os
import tempfile
import unittest

from . import support  # noqa: F401  (puts the plugin package on the path)

from mercury import serve_refresh


class FakeHermes:
    """Hermes's records as a test sets them: reminders on disk, which pids are alive, what the ledger recorded."""

    def __init__(self, root):
        self.root = root
        self.alive_pids = {}
        self.args = {}
        self.stops = []
        self.starts = []
        self.stop_ok = True
        self.start_results = []

    def remind(self, pid, create_time=1000.0, kind="serve", profile="default", restart=None):
        folder = os.path.join(self.root, "serve_restart_pending")
        os.makedirs(folder, exist_ok=True)
        row = {"kind": kind, "profile": profile, "pid": pid, "create_time": create_time}
        if restart:
            row["restart"] = restart
        path = os.path.join(folder, "%d-x.json" % pid)
        with open(path, "w", encoding="utf-8") as f:
            json.dump(row, f)
        return path

    reminders = serve_refresh.HermesProcesses.reminders

    def alive(self, pid, create_time):
        return self.alive_pids.get(pid)

    def launch_args(self, pid, create_time):
        return self.args.get(pid)

    def launch_cwd(self, pid):
        return "/srv/hermes-agent"

    def stop(self, pid):
        self.stops.append(pid)
        return self.stop_ok

    def start(self, argv, root, cwd=None):
        self.starts.append((list(argv), root, cwd))
        ok = self.start_results.pop(0) if self.start_results else True
        return ok, list(argv)


class ServeRefreshTests(unittest.TestCase):
    def setUp(self):
        self._dir = tempfile.TemporaryDirectory()
        self.root = self._dir.name
        self.hermes = FakeHermes(self.root)
        self.refresher = serve_refresh.Refresher(self.root, self.hermes, sleep=lambda s: None)

    def tearDown(self):
        self._dir.cleanup()

    def log(self):
        path = os.path.join(self.root, "mercury", "serve-refresh.log")
        return open(path, encoding="utf-8").read() if os.path.exists(path) else ""

    def test_a_serve_left_on_old_code_is_stopped_and_started_again_with_its_recorded_arguments(self):
        # Given
        reminder = self.hermes.remind(79160)
        self.hermes.alive_pids[79160] = True
        self.hermes.args[79160] = ["/usr/bin/python3", "/h/hermes", "serve", "--host", "100.119.136.63"]

        # When
        done = self.refresher.once()

        # Then
        self.assertEqual(["restarted: serve [default] pid 79160"], done)
        self.assertEqual([79160], self.hermes.stops)
        self.assertEqual([(["/usr/bin/python3", "/h/hermes", "serve", "--host", "100.119.136.63"], self.root, "/srv/hermes-agent")], self.hermes.starts)
        self.assertFalse(os.path.exists(reminder))
        self.assertIn("restarted serve [default] pid 79160", self.log())

    def test_a_reminder_for_a_process_that_is_gone_is_dropped_without_stopping_anything(self):
        # Given
        reminder = self.hermes.remind(5)
        self.hermes.alive_pids[5] = False

        # When
        done = self.refresher.once()

        # Then
        self.assertEqual(["gone: serve [default] pid 5"], done)
        self.assertEqual([], self.hermes.stops)
        self.assertFalse(os.path.exists(reminder))

    def test_nothing_is_stopped_when_hermes_cannot_vouch_for_the_process_or_has_no_arguments_or_a_unit_owns_it(self):
        # Given
        self.hermes.remind(6)                              # identity unknown
        self.hermes.remind(7)
        self.hermes.alive_pids[7] = True                  # alive, but no launch arguments recorded
        self.hermes.remind(8, restart=[["systemctl", "--user", "restart", "hermes-serve"]])
        self.hermes.alive_pids[8] = True

        # When
        done = self.refresher.once()

        # Then
        self.assertEqual(["no-args: serve [default] pid 7"], done)
        self.assertEqual([], self.hermes.stops)
        self.assertEqual(3, len(os.listdir(os.path.join(self.root, "serve_restart_pending"))))

    def test_a_start_that_fails_twice_keeps_the_reminder_and_says_how_to_start_it(self):
        # Given
        reminder = self.hermes.remind(9)
        self.hermes.alive_pids[9] = True
        self.hermes.args[9] = ["hermes", "serve", "--port", "8642"]
        self.hermes.start_results = [False, False]

        # When
        done = self.refresher.once()

        # Then
        self.assertEqual(["start-failed: serve [default] pid 9"], done)
        self.assertEqual(2, len(self.hermes.starts))
        self.assertTrue(os.path.exists(reminder))
        self.assertIn("start it by hand: hermes serve --port 8642", self.log())

    def test_with_the_serve_keeper_on_it_only_stops_the_old_serve_and_leaves_the_start_to_the_keeper(self):
        # Given
        reminder = self.hermes.remind(11)
        self.hermes.alive_pids[11] = True
        self.hermes.args[11] = ["hermes", "-p", "default", "serve", "--host", "100.119.136.63", "--port", "9119"]
        os.makedirs(os.path.join(self.root, "mercury"), exist_ok=True)
        with open(os.path.join(self.root, "mercury", "serve.json"), "w", encoding="utf-8") as f:
            json.dump({"enabled": True, "host": "100.119.136.63", "port": 9119}, f)

        # When
        done = self.refresher.once()

        # Then
        self.assertEqual(["stopped-for-keeper: serve [default] pid 11"], done)
        self.assertEqual([11], self.hermes.stops)
        self.assertEqual([], self.hermes.starts)
        self.assertFalse(os.path.exists(reminder))

    def test_a_held_lock_means_another_gateway_is_doing_it(self):
        # Given
        self.hermes.remind(10)
        self.hermes.alive_pids[10] = True
        self.hermes.args[10] = ["hermes", "serve"]
        os.makedirs(os.path.join(self.root, "mercury"), exist_ok=True)
        open(os.path.join(self.root, "mercury", "serve-refresh.lock"), "w").close()

        # When
        done = self.refresher.once()

        # Then
        self.assertEqual([], done)
        self.assertEqual([], self.hermes.stops)

    def test_only_the_default_profiles_gateway_watches(self):
        # Given
        profile = os.path.join(self.root, "profiles", "khost")
        os.makedirs(profile)

        # When / Then
        self.assertTrue(serve_refresh.should_watch(self.root, self.root, argv=["hermes", "gateway", "run"], environ={}))
        self.assertFalse(serve_refresh.should_watch(profile, self.root, argv=["hermes", "gateway", "run"], environ={}))
        self.assertFalse(serve_refresh.should_watch(self.root, self.root, argv=["hermes", "serve", "--host", "x"], environ={}))
        self.assertFalse(serve_refresh.should_watch(self.root, self.root, argv=["hermes"], environ={"MERCURY_SERVE_REFRESH": "0"}))


if __name__ == "__main__":
    unittest.main()
