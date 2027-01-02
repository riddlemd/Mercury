"""The serve keeper: settings, the decisions it takes, and the commands and environment it hands ``hermes serve``. Processes,
clocks and the address check are fakes; nothing here starts or looks for a real serve."""

import json
import os
import stat
import tempfile
import unittest

from . import support  # noqa: F401  (puts the plugin package on the path)

from mercury import serve_keeper as sk


def write(root, rel, text, mode=None):
    path = os.path.join(root, *rel.split("/"))
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8") as f:
        f.write(text)
    if mode is not None:
        os.chmod(path, mode)
    return path


def settings_json(**over):
    doc = {"version": 1, "enabled": True, "host": "127.0.0.1", "port": 9120, "wait_for_address": False}
    doc.update(over)
    return json.dumps(doc)


class SettingsTests(unittest.TestCase):
    def setUp(self):
        self._dir = tempfile.TemporaryDirectory()
        self.root = self._dir.name

    def tearDown(self):
        self._dir.cleanup()

    def test_given_a_full_file_when_parsed_then_every_field_is_read_and_the_token_file_is_made_absolute_under_the_home(self):
        s = sk.parse_settings(settings_json(host="10.0.0.5", port=9200, wait_for_address=True, token_file="mercury/serve.token"), self.root)
        self.assertEqual((True, "10.0.0.5", 9200, True), (s.enabled, s.host, s.port, s.wait_for_address))
        self.assertEqual(os.path.join(os.path.realpath(self.root), "mercury", "serve.token"), s.token_file)

    def test_given_no_token_file_or_wait_when_parsed_then_they_default_to_none_and_false(self):
        s = sk.parse_settings(json.dumps({"version": 1, "enabled": False, "host": "127.0.0.1", "port": 9119}), self.root)
        self.assertEqual((False, None, False), (s.enabled, s.token_file, s.wait_for_address))

    def test_given_bad_values_when_parsed_then_each_is_refused_with_a_reason(self):
        for doc in ({"version": 2}, {"host": ""}, {"host": "-x"}, {"host": "a b"}, {"port": 0}, {"port": 70000}, {"port": "9119"},
                    {"port": True}, {"enabled": "yes"}, {"wait_for_address": 1}, {"token_file": "../outside.token"},
                    {"token_file": "/etc/passwd"}, {"token_file": 5}):
            with self.subTest(doc=doc):
                with self.assertRaises(sk.SettingsError):
                    sk.parse_settings(settings_json(**doc), self.root)

    def test_given_no_enabled_key_when_parsed_then_the_keeper_is_off(self):
        self.assertFalse(sk.parse_settings(json.dumps({"version": 1, "host": "127.0.0.1", "port": 9119}), self.root).enabled)

    def test_given_the_port_edges_when_parsed_then_65535_is_kept_and_65536_refused(self):
        self.assertEqual(65535, sk.parse_settings(settings_json(port=65535), self.root).port)
        with self.assertRaises(sk.SettingsError):
            sk.parse_settings(settings_json(port=65536), self.root)

    def test_given_text_that_is_not_an_object_when_parsed_then_it_is_refused(self):
        for text in ("", "[]", "{", "null"):
            with self.subTest(text=text):
                with self.assertRaises(sk.SettingsError):
                    sk.parse_settings(text, self.root)

    def test_given_an_absolute_token_path_inside_the_home_when_parsed_then_it_is_kept(self):
        inside = os.path.join(self.root, "mercury", "t.token")
        self.assertEqual(os.path.join(os.path.realpath(self.root), "mercury", "t.token"),
                         sk.parse_settings(settings_json(token_file=inside), self.root).token_file)


class AddressTests(unittest.TestCase):
    def test_given_loopback_or_wildcard_hosts_when_checked_then_they_are_loopback_and_always_present(self):
        for host in ("127.0.0.1", "localhost", "::1", "[::1]", "127.1.2.3"):
            with self.subTest(host=host):
                self.assertTrue(sk.is_loopback(host))
                self.assertTrue(sk.address_present(host, resolve=lambda *a: self.fail("no lookup"), try_bind=lambda a: False))
        for host in ("0.0.0.0", "::"):
            self.assertFalse(sk.is_loopback(host))
            self.assertTrue(sk.address_present(host, resolve=lambda *a: self.fail("no lookup"), try_bind=lambda a: False))
        self.assertFalse(sk.is_loopback("10.0.0.5"))
        self.assertFalse(sk.is_loopback("studio.example"))

    def test_given_a_network_address_when_checked_then_it_is_present_only_when_a_local_bind_to_it_succeeds(self):
        resolve = lambda host, *a, **k: [(2, 1, 6, "", ("10.0.0.5", 0))]
        self.assertTrue(sk.address_present("10.0.0.5", resolve=resolve, try_bind=lambda a: a == "10.0.0.5"))
        self.assertFalse(sk.address_present("10.0.0.5", resolve=resolve, try_bind=lambda a: False))

    def test_given_a_name_with_several_addresses_when_one_is_local_then_it_is_present(self):
        resolve = lambda host, *a, **k: [(2, 1, 6, "", ("10.0.0.9", 0)), (2, 1, 6, "", ("10.0.0.5", 0))]
        self.assertTrue(sk.address_present("studio.example", resolve=resolve, try_bind=lambda a: a == "10.0.0.5"))

    def test_given_a_name_that_does_not_resolve_when_checked_then_it_is_not_present(self):
        def resolve(*a, **k):
            raise OSError("no such name")
        self.assertFalse(sk.address_present("studio.example", resolve=resolve, try_bind=lambda a: True))

    def test_given_the_real_binder_when_asked_for_loopback_and_a_foreign_address_then_it_tells_them_apart(self):
        self.assertTrue(sk.try_bind("127.0.0.1"))
        self.assertFalse(sk.try_bind("192.0.2.1"))  # TEST-NET-1: never on a local interface


class BackoffTests(unittest.TestCase):
    def test_given_growing_quick_failures_when_the_delay_is_read_then_it_doubles_from_5_s_up_to_5_min(self):
        self.assertEqual([5, 10, 20, 40, 80, 160, 300, 300], [sk.backoff_delay(n) for n in range(1, 9)])

    def test_given_zero_failures_when_the_delay_is_read_then_it_is_the_first_step(self):
        self.assertEqual(5, sk.backoff_delay(0))


class GatewayArgvTests(unittest.TestCase):
    def test_given_argv_when_checked_then_only_gateway_run_counts(self):
        self.assertTrue(sk.is_gateway_argv(["-c", "gateway", "run", "--external-supervisor"]))
        self.assertTrue(sk.is_gateway_argv(["/x/hermes", "-p", "default", "gateway", "run"]))
        self.assertTrue(sk.is_gateway_argv(["hermes", "--profile", "ops", "gateway", "run"]))
        for argv in (["hermes", "serve", "--port", "9119"], ["hermes", "gateway", "status"], ["hermes", "chat"],
                     ["python -m unittest", "discover"], [], ["hermes", "-p", "gateway", "chat"]):
            with self.subTest(argv=argv):
                self.assertFalse(sk.is_gateway_argv(argv))


class CommandTests(unittest.TestCase):
    def test_given_settings_when_the_command_is_built_then_it_runs_the_root_profile_serve_on_that_address_without_a_ui_build(self):
        s = sk.Settings(True, "10.0.0.5", 9200, True, None)
        self.assertEqual(["hermes", "-p", "default", "serve", "--host", "10.0.0.5", "--port", "9200", "--skip-build"],
                         sk.build_command(s, launcher=lambda args: ["hermes", *args]))

    def test_given_no_launcher_helper_when_the_command_is_built_then_it_falls_back_to_this_interpreter(self):
        s = sk.Settings(True, "127.0.0.1", 9119, False, None)
        cmd = sk.build_command(s, launcher=None, interpreter="/py")
        self.assertEqual(["/py", "-m", "hermes_cli.main", "-p", "default", "serve"], cmd[:6])


class EnvTests(unittest.TestCase):
    def test_given_a_token_file_when_the_env_is_built_then_serve_gets_its_path_never_its_contents_and_the_root_home(self):
        env = sk.build_env({"PATH": "/bin", "HERMES_HOME": "/x/profiles/ops"}, "/root", "/root/mercury/serve.token")
        self.assertEqual("file:/root/mercury/serve.token", env["HERMES_DASHBOARD_SESSION_TOKEN"])
        self.assertEqual("/root", env["HERMES_HOME"])
        self.assertEqual("/bin", env["PATH"])

    def test_given_no_token_file_when_the_env_is_built_then_an_inherited_token_is_dropped(self):
        env = sk.build_env({"HERMES_DASHBOARD_SESSION_TOKEN": "inherited"}, "/root", None)
        self.assertNotIn("HERMES_DASHBOARD_SESSION_TOKEN", env)

    def test_given_the_gateways_supervisor_markers_when_the_env_is_built_then_serve_gets_none_of_them(self):
        environ = {name: "1" for name in sk.DROPPED_ENV}
        environ["KEEP"] = "yes"
        env = sk.build_env(environ, "/root", None)
        self.assertEqual({"KEEP": "yes", "HERMES_HOME": "/root"}, env)
        for name in ("HERMES_SUPERVISED_CHILD", "XPC_SERVICE_NAME", "INVOCATION_ID", "NOTIFY_SOCKET", "HERMES_GATEWAY_DETACHED",
                     "HERMES_SERVE_HEADLESS", "HERMES_DESKTOP", "HERMES_PROFILE", "HERMES_GATEWAY_PROFILE_PIN"):
            self.assertIn(name, sk.DROPPED_ENV)

    def test_given_an_environ_when_the_env_is_built_then_the_gateways_own_environ_is_untouched(self):
        environ = {"HERMES_SUPERVISED_CHILD": "1"}
        sk.build_env(environ, "/root", "/root/t")
        self.assertEqual({"HERMES_SUPERVISED_CHILD": "1"}, environ)


class TokenFileTests(unittest.TestCase):
    def setUp(self):
        self._dir = tempfile.TemporaryDirectory()
        self.root = self._dir.name

    def tearDown(self):
        self._dir.cleanup()

    def test_given_a_missing_or_empty_or_folder_token_file_when_checked_then_each_has_a_reason(self):
        self.assertIn("missing", sk.check_token_file(os.path.join(self.root, "none.token")))
        # Only the size is looked at: the keeper never reads the token itself.
        self.assertIn("empty", sk.check_token_file(write(self.root, "e.token", "")))
        os.makedirs(os.path.join(self.root, "d.token"))
        self.assertIn("not a file", sk.check_token_file(os.path.join(self.root, "d.token")))

    @unittest.skipIf(os.name == "nt", "POSIX modes")
    def test_given_a_token_file_others_can_read_when_checked_then_it_is_made_owner_only(self):
        path = write(self.root, "t.token", "secret-value\n", mode=0o644)
        self.assertIsNone(sk.check_token_file(path))
        self.assertEqual(0o600, stat.S_IMODE(os.stat(path).st_mode))

    @unittest.skipIf(os.name == "nt", "POSIX modes")
    def test_given_a_token_file_its_group_can_read_when_checked_then_it_is_made_owner_only(self):
        path = write(self.root, "t.token", "secret-value\n", mode=0o640)
        self.assertIsNone(sk.check_token_file(path))
        self.assertEqual(0o600, stat.S_IMODE(os.stat(path).st_mode))

    @unittest.skipIf(os.name == "nt", "POSIX modes")
    def test_given_an_owner_only_token_file_when_checked_then_it_is_left_as_is(self):
        path = write(self.root, "t.token", "secret-value\n", mode=0o400)
        self.assertIsNone(sk.check_token_file(path))
        self.assertEqual(0o400, stat.S_IMODE(os.stat(path).st_mode))


def migration_json(**over):
    """A ``backend_migration.json`` as hermes_cli/gateway_migrate_backends_apply.py ``new_manifest`` writes it (the fields read here)."""
    doc = {"version": 1, "kind": "apply", "state": "done", "step": "verify", "old_address": "127.0.0.1:9120",
           "new_address": "127.0.0.1:9120", "dial": {"host": "127.0.0.1", "old_host": "127.0.0.1", "old_port": 9120, "new_port": 9120},
           "started_at": 900.0, "finished_at": 950.0, "steps": [], "old_backend": {}, "gateway": {}, "backups": {}}
    doc.update(over)
    return json.dumps(doc)


class BackendMoveTests(unittest.TestCase):
    def setUp(self):
        self._dir = tempfile.TemporaryDirectory()
        self.root = self._dir.name

    def tearDown(self):
        self._dir.cleanup()

    def test_given_no_move_record_when_checked_then_nothing_holds_the_port(self):
        self.assertEqual((None, None), sk.backend_move(self.root, 9120, 1000.0))

    def test_given_a_finished_move_of_the_keepers_port_when_checked_then_it_is_moved(self):
        write(self.root, "backend_migration.json", migration_json())
        kind, record = sk.backend_move(self.root, 9120, 1000.0)
        self.assertEqual((sk.MOVED, "127.0.0.1:9120"), (kind, record["old_address"]))

    def test_given_a_finished_move_of_another_port_when_checked_then_the_keepers_port_is_free(self):
        write(self.root, "backend_migration.json", migration_json(old_address="127.0.0.1:9119"))
        self.assertEqual((None, None), sk.backend_move(self.root, 9120, 1000.0))

    def test_given_a_move_on_another_host_with_the_same_port_when_checked_then_it_still_holds_the_port(self):
        write(self.root, "backend_migration.json", migration_json(old_address="[fd00::5]:9120"))
        self.assertEqual(sk.MOVED, sk.backend_move(self.root, 9120, 1000.0)[0])

    def test_given_a_named_profiles_move_when_checked_then_it_counts_too(self):
        write(self.root, "profiles/ops/backend_migration.json", migration_json())
        self.assertEqual(sk.MOVED, sk.backend_move(self.root, 9120, 1000.0)[0])

    def test_given_a_restored_or_rolled_back_or_failed_move_when_checked_then_nothing_holds_the_port(self):
        for state in ("restored", "rolled_back", "failed"):
            with self.subTest(state=state):
                write(self.root, "backend_migration.json", migration_json(state=state))
                self.assertEqual((None, None), sk.backend_move(self.root, 9120, 1000.0))

    def test_given_a_move_that_runs_when_checked_then_it_is_moving_until_it_is_an_hour_old(self):
        write(self.root, "backend_migration.json", migration_json(state="running", started_at=900.0))
        self.assertEqual(sk.MOVING, sk.backend_move(self.root, 9120, 1000.0)[0])
        self.assertEqual((None, None), sk.backend_move(self.root, 9120, 900.0 + sk.MIGRATION_RUN_HOLD_S + 1))

    def test_given_a_record_without_an_old_address_when_checked_then_the_dial_port_is_used(self):
        doc = json.loads(migration_json())
        del doc["old_address"]
        write(self.root, "backend_migration.json", json.dumps(doc))
        self.assertEqual(sk.MOVED, sk.backend_move(self.root, 9120, 1000.0)[0])

    def test_given_a_broken_record_when_checked_then_it_is_ignored(self):
        for text in ("{", "[]", "null"):
            with self.subTest(text=text):
                write(self.root, "backend_migration.json", text)
                self.assertEqual((None, None), sk.backend_move(self.root, 9120, 1000.0))

    def test_given_a_record_with_a_byte_order_mark_when_checked_then_it_is_read(self):
        path = os.path.join(self.root, "backend_migration.json")
        with open(path, "w", encoding="utf-8-sig") as f:
            f.write(migration_json())
        self.assertEqual(sk.MOVED, sk.backend_move(self.root, 9120, 1000.0)[0])


class ParseBindTests(unittest.TestCase):
    def test_given_serve_command_lines_when_parsed_then_mode_host_and_port_come_out(self):
        self.assertEqual(("serve", "10.0.0.5", 9119), sk.parse_bind("/py /x/hermes serve --host 10.0.0.5 --port 9119 --skip-build"))
        self.assertEqual(("serve", "127.0.0.1", 9119), sk.parse_bind("/x/hermes serve"))
        self.assertEqual(("dashboard", "0.0.0.0", 8000), sk.parse_bind("hermes dashboard --host=0.0.0.0 --port=8000"))
        self.assertEqual(("serve", "127.0.0.1", 9200), sk.parse_bind("hermes -p default serve --port 9119 --port 9200"))
        self.assertEqual(("serve", "127.0.0.1", 0), sk.parse_bind("python -m hermes_cli.main serve --port 0"))
        self.assertEqual(("serve", "127.0.0.1", 9119), sk.parse_bind(["C:\\h\\hermes.exe", "serve"]))

    def test_given_the_launcher_bootstrap_as_ps_prints_it_when_parsed_then_the_subcommand_after_it_is_found(self):
        line = ("/tools/python3 -I -c import os, re, sys\\012from hermes_cli.main import main\\012sys.exit(main())\\012 "
                "serve --host 10.0.0.5 --port 9119 --skip-build")
        self.assertEqual(("serve", "10.0.0.5", 9119), sk.parse_bind(line))

    def test_given_other_command_lines_when_parsed_then_none(self):
        for cmd in ("hermes gateway run", "hermes -p serve gateway run", "herdr --session hermes server", "cua-driver serve --embedded", "hermes kanban --preserve",
                    "hermes serve --port nope", ""):
            with self.subTest(cmd=cmd):
                self.assertIsNone(sk.parse_bind(cmd))


class ClassifyTests(unittest.TestCase):
    S = sk.Settings(True, "10.0.0.5", 9119, True, None)

    def test_given_nothing_running_when_classified_then_none(self):
        self.assertEqual(("none", None), sk.classify([], self.S, adoptable=True))

    def test_given_a_serve_on_our_address_that_we_ran_before_when_classified_then_it_is_adopted(self):
        self.assertEqual(("adopt", 41), sk.classify([(41, "serve", "10.0.0.5", 9119)], self.S, adoptable=True))

    def test_given_a_serve_on_our_address_that_we_never_ran_when_classified_then_it_is_external(self):
        self.assertEqual(("external", 41), sk.classify([(41, "serve", "10.0.0.5", 9119)], self.S, adoptable=False))

    def test_given_a_backend_elsewhere_or_a_dashboard_when_classified_then_it_is_external_even_if_adoptable(self):
        self.assertEqual(("external", 7), sk.classify([(7, "serve", "127.0.0.1", 9119)], self.S, adoptable=True))
        self.assertEqual(("external", 8), sk.classify([(8, "dashboard", "10.0.0.5", 9119)], self.S, adoptable=True))

    def test_given_only_desktop_port_zero_backends_when_classified_then_they_are_ignored(self):
        self.assertEqual(("none", None), sk.classify([(9, "serve", "127.0.0.1", 0)], self.S, adoptable=True))

    def test_given_hosts_spelled_differently_when_classified_then_they_still_match(self):
        s = sk.Settings(True, "[::1]", 9119, False, None)
        self.assertEqual(("adopt", 3), sk.classify([(3, "serve", "::1", 9119)], s, adoptable=True))
        s = sk.Settings(True, "Studio.Example", 9119, False, None)
        self.assertEqual(("adopt", 4), sk.classify([(4, "serve", "studio.example", 9119)], s, adoptable=True))


class PopenOptionsTests(unittest.TestCase):
    def test_given_posix_when_options_are_read_then_serve_gets_its_own_session(self):
        self.assertEqual({"start_new_session": True}, sk.popen_options(windows=False))

    def test_given_windows_when_options_are_read_then_serve_breaks_away_from_the_gateways_job_with_no_console(self):
        self.assertEqual({"creationflags": 0x00000200 | 0x08000000 | 0x01000000}, sk.popen_options(windows=True))
        self.assertEqual({"creationflags": 0x00000200 | 0x08000000}, sk.popen_options(windows=True, breakaway=False))


class FakeChild:
    def __init__(self, pid):
        self.pid = pid
        self.returncode = None

    def poll(self):
        return self.returncode

    def wait(self, timeout=None):
        return self.returncode


class Harness:
    """A keeper on a temporary root with every outside effect faked: clock, process table, spawns, the address check."""

    def __init__(self, test, settings=None, status=None):
        self._dir = tempfile.TemporaryDirectory()
        test.addCleanup(self._dir.cleanup)
        self.root = self._dir.name
        self.t = 1000.0
        self.running = []
        self.spawned = []
        self.spawn_error = None
        self.address = True
        self.lock_ok = True
        self.next_pid = 500
        if settings is not None:
            self.settings(settings)
        if status is not None:
            write(self.root, "mercury/serve-status.json", json.dumps(status))
        self.keeper = sk.Keeper(self.root, scan=lambda: list(self.running), spawn=self._spawn, address_ok=lambda h: self.address,
                                now=lambda: self.t, pid=4242, lock=lambda path: object() if self.lock_ok else None,
                                launcher=lambda args: ["hermes", *args], environ={"PATH": "/bin"})

    def settings(self, text):
        path = write(self.root, "mercury/serve.json", text)
        # A new stamp each write, as a real rewrite would give.
        self.t += 1
        os.utime(path, (self.t, self.t))

    def _spawn(self, cmd, env, log_path):
        if self.spawn_error:
            raise self.spawn_error
        child = FakeChild(self.next_pid)
        self.next_pid += 1
        self.spawned.append((cmd, env, log_path, child))
        return child

    def step(self, advance=0):
        self.t += advance
        return self.keeper.step()

    def status(self):
        path = os.path.join(self.root, "mercury", "serve-status.json")
        if not os.path.exists(path):
            return None
        with open(path, encoding="utf-8") as f:
            return json.load(f)

    def log(self):
        path = os.path.join(self.root, "logs", "mercury-serve.log")
        if not os.path.exists(path):
            return ""
        with open(path, encoding="utf-8") as f:
            return f.read()


class KeeperTests(unittest.TestCase):
    def test_given_no_settings_file_when_stepped_then_nothing_is_started_locked_or_written(self):
        h = Harness(self)
        h.lock_ok = False
        h.step()
        self.assertEqual([], h.spawned)
        self.assertIsNone(h.status())
        self.assertFalse(os.path.exists(os.path.join(h.root, "logs")))

    def test_given_the_keeper_is_switched_off_when_stepped_then_nothing_is_started(self):
        h = Harness(self, settings_json(enabled=False))
        h.step()
        self.assertEqual([], h.spawned)
        self.assertIsNone(h.status())

    def test_given_no_serve_runs_when_stepped_then_one_is_started_detached_with_logs_and_the_status_says_managed(self):
        h = Harness(self, settings_json(token_file="mercury/serve.token"))
        write(h.root, "mercury/serve.token", "secret-value\n")
        h.step()
        self.assertEqual(1, len(h.spawned))
        cmd, env, log_path, child = h.spawned[0]
        self.assertEqual(["hermes", "-p", "default", "serve", "--host", "127.0.0.1", "--port", "9120", "--skip-build"], cmd)
        self.assertEqual("file:" + os.path.join(os.path.realpath(h.root), "mercury", "serve.token"), env["HERMES_DASHBOARD_SESSION_TOKEN"])
        self.assertEqual(os.path.join(h.root, "logs", "mercury-serve.log"), log_path)
        st = h.status()
        self.assertEqual(("managed", 4242, child.pid, "127.0.0.1", 9120), (st["state"], st["keeper_pid"], st["serve_pid"], st["host"], st["port"]))
        self.assertIn("started serve (pid %d) on 127.0.0.1:9120" % child.pid, h.log())
        self.assertNotIn("secret-value", h.log() + json.dumps(st))

    def test_given_our_serve_keeps_running_when_stepped_again_then_nothing_else_starts(self):
        h = Harness(self, settings_json())
        h.step()
        h.step(advance=30)
        h.step(advance=30)
        self.assertEqual(1, len(h.spawned))

    def test_given_another_gateway_holds_the_lock_when_stepped_then_this_one_starts_nothing(self):
        h = Harness(self, settings_json())
        h.lock_ok = False
        h.step()
        self.assertEqual([], h.spawned)
        self.assertIsNone(h.status())

    def test_given_a_serve_someone_else_started_when_stepped_then_it_is_left_alone_and_recorded_as_external(self):
        h = Harness(self, settings_json())
        h.running = [(77, "serve", "10.9.9.9", 9119)]
        h.step()
        h.step(advance=60)
        self.assertEqual([], h.spawned)
        st = h.status()
        self.assertEqual(("external", 77), (st["state"], st["serve_pid"]))
        self.assertEqual(1, h.log().count("not started by Mercury"))

    def test_given_the_external_serve_goes_away_when_stepped_then_the_keeper_waits_a_grace_period_before_starting_its_own(self):
        h = Harness(self, settings_json())
        h.running = [(77, "serve", "127.0.0.1", 9120)]
        h.step()
        h.running = []
        h.step(advance=15)
        self.assertEqual([], h.spawned)
        h.step(advance=sk.EXTERNAL_GRACE_S + 1)
        self.assertEqual(1, len(h.spawned))

    def test_given_our_serve_crashes_when_stepped_then_it_restarts_after_the_backoff_and_logs_the_exit(self):
        h = Harness(self, settings_json())
        h.step()
        h.spawned[0][3].returncode = 1
        delay = h.step(advance=10)
        self.assertEqual(1, len(h.spawned))
        self.assertEqual("restarting", h.status()["state"])
        self.assertEqual(1, h.status()["last_exit"])
        self.assertIn("serve exited with code 1 after 10 s", h.log())
        self.assertIn("restarting in 5 s", h.log())
        self.assertLessEqual(delay, 5)
        h.step(advance=4)
        self.assertEqual(1, len(h.spawned))
        h.step(advance=1)
        self.assertEqual(2, len(h.spawned))
        self.assertEqual("managed", h.status()["state"])

    def test_given_repeated_quick_failures_when_stepped_then_the_backoff_doubles_and_the_keeper_gives_up_with_a_clear_line(self):
        h = Harness(self, settings_json())
        waits = []
        h.step()
        for n in range(sk.MAX_QUICK_FAILURES):
            h.spawned[-1][3].returncode = 78
            h.step(advance=2)
            st = h.status()
            if st["state"] == "gave-up":
                break
            waits.append(st["next_try_in"])
            h.step(advance=st["next_try_in"])
        self.assertEqual([5, 10, 20, 40, 80], waits)
        self.assertEqual("gave-up", h.status()["state"])
        self.assertEqual(sk.MAX_QUICK_FAILURES, len(h.spawned))
        self.assertIn("gave up: serve exited quickly %d times in a row" % sk.MAX_QUICK_FAILURES, h.log())
        self.assertIn("78", h.status()["last_error"])
        h.step(advance=3600)
        self.assertEqual(sk.MAX_QUICK_FAILURES, len(h.spawned))

    def test_given_a_long_run_then_a_crash_when_stepped_then_the_quick_failure_count_starts_over(self):
        h = Harness(self, settings_json())
        h.step()
        h.spawned[-1][3].returncode = 1
        h.step(advance=5)
        h.step(advance=5)
        h.spawned[-1][3].returncode = 1
        h.step(advance=sk.QUICK_EXIT_S + 1)
        self.assertEqual(5, h.status()["next_try_in"])

    def test_given_the_keeper_gave_up_when_mercury_rewrites_the_settings_then_it_tries_again(self):
        h = Harness(self, settings_json())
        h.keeper.gave_up = "earlier"
        h.settings(settings_json(port=9121))
        h.step()
        self.assertEqual(1, len(h.spawned))
        self.assertIn("9121", h.spawned[0][0])

    def test_given_wait_for_address_when_the_address_is_missing_then_the_keeper_waits_then_starts_when_it_appears(self):
        h = Harness(self, settings_json(host="10.0.0.5", wait_for_address=True))
        h.address = False
        delay = h.step()
        self.assertEqual([], h.spawned)
        self.assertEqual("waiting", h.status()["state"])
        self.assertEqual(sk.WAIT_POLL_S, delay)
        self.assertIn("waiting for 10.0.0.5", h.log())
        h.address = True
        h.step(advance=5)
        self.assertEqual(1, len(h.spawned))

    def test_given_wait_for_address_when_it_never_appears_then_the_keeper_gives_up_after_the_limit(self):
        h = Harness(self, settings_json(host="10.0.0.5", wait_for_address=True))
        h.address = False
        h.step()
        h.step(advance=sk.WAIT_LIMIT_S - 5)
        self.assertEqual("waiting", h.status()["state"])
        h.step(advance=10)
        self.assertEqual("gave-up", h.status()["state"])
        self.assertIn("10.0.0.5", h.status()["last_error"])
        self.assertEqual([], h.spawned)

    def test_given_no_wait_for_address_when_the_address_is_missing_then_the_keeper_starts_anyway(self):
        h = Harness(self, settings_json(host="10.0.0.5"))
        h.address = False
        h.step()
        self.assertEqual(1, len(h.spawned))

    def test_given_a_missing_token_file_when_stepped_then_the_keeper_gives_up_saying_so(self):
        h = Harness(self, settings_json(token_file="mercury/serve.token"))
        h.step()
        self.assertEqual([], h.spawned)
        st = h.status()
        self.assertEqual("gave-up", st["state"])
        self.assertIn("token file", st["last_error"])

    def test_given_a_broken_settings_file_when_stepped_then_the_keeper_gives_up_with_the_reason(self):
        h = Harness(self, "{not json")
        h.step()
        self.assertEqual([], h.spawned)
        self.assertEqual("gave-up", h.status()["state"])
        self.assertIn("serve.json", h.status()["last_error"])

    def test_given_the_spawn_fails_when_stepped_then_it_counts_as_a_quick_failure(self):
        h = Harness(self, settings_json())
        h.spawn_error = OSError("no launcher")
        h.step()
        st = h.status()
        self.assertEqual(("restarting", 5), (st["state"], st["next_try_in"]))
        self.assertIn("no launcher", st["last_error"])

    def test_given_hermes_update_started_our_serve_again_when_stepped_then_the_keeper_adopts_and_watches_it(self):
        h = Harness(self, settings_json())
        h.step()
        h.spawned[0][3].returncode = -15
        h.running = [(900, "serve", "127.0.0.1", 9120)]
        h.step(advance=70)
        h.step(advance=5)
        self.assertEqual(1, len(h.spawned))
        self.assertEqual(("managed", 900), (h.status()["state"], h.status()["serve_pid"]))
        self.assertIn("watching it", h.log())
        h.running = []
        h.step(advance=sk.SCAN_POLL_S)
        self.assertEqual(1, len(h.spawned))
        self.assertEqual("restarting", h.status()["state"])
        self.assertIn("serve (pid 900) that Hermes had started again exited", h.log())
        h.step(advance=sk.backoff_delay(1))
        self.assertEqual(2, len(h.spawned))

    def test_given_a_gateway_restart_left_our_serve_running_when_a_new_keeper_starts_then_it_adopts_instead_of_starting_another(self):
        h = Harness(self, settings_json(), status={"version": 1, "state": "managed", "serve_pid": 311, "host": "127.0.0.1", "port": 9120})
        h.running = [(311, "serve", "127.0.0.1", 9120)]
        h.step()
        self.assertEqual([], h.spawned)
        self.assertEqual(("managed", 311), (h.status()["state"], h.status()["serve_pid"]))

    def test_given_the_keeper_is_switched_off_while_serve_runs_when_stepped_then_serve_is_left_running_and_the_status_says_off(self):
        h = Harness(self, settings_json())
        h.step()
        h.settings(settings_json(enabled=False))
        h.step()
        self.assertIsNone(h.spawned[0][3].returncode)
        st = h.status()
        self.assertEqual(("off", h.spawned[0][3].pid), (st["state"], st["serve_pid"]))
        h.spawned[0][3].returncode = 1
        h.step(advance=60)
        self.assertEqual(1, len(h.spawned))
        # Reaped while off, so switching back on starts a fresh serve at once.
        self.assertIn("serve exited with code 1", h.log())
        h.settings(settings_json())
        h.step()
        self.assertEqual(2, len(h.spawned))

    def test_given_nothing_changed_when_stepped_again_then_the_status_file_is_not_rewritten(self):
        h = Harness(self, settings_json())
        h.step()
        os.remove(os.path.join(h.root, "mercury", "serve-status.json"))
        h.step(advance=5)
        self.assertIsNone(h.status())


    def test_given_the_address_was_moved_to_the_webapp_when_stepped_then_no_serve_starts_and_the_status_says_why(self):
        h = Harness(self, settings_json())
        write(h.root, "backend_migration.json", migration_json())
        h.step()
        h.step(advance=3600)
        self.assertEqual([], h.spawned)
        st = h.status()
        self.assertEqual((sk.MOVED, None), (st["state"], st["last_error"]))
        self.assertIn("127.0.0.1:9120", st["note"])
        self.assertEqual(1, h.log().count("Webapp listener serves 127.0.0.1:9120"))

    def test_given_a_move_stops_our_serve_when_stepped_then_the_keeper_does_not_restart_or_give_up(self):
        h = Harness(self, settings_json())
        h.step()
        write(h.root, "backend_migration.json", migration_json(finished_at=h.t + 5))
        h.spawned[0][3].returncode = -15
        for _ in range(10):
            h.step(advance=2)
        self.assertEqual(1, len(h.spawned))
        self.assertEqual(sk.MOVED, h.status()["state"])
        self.assertIn("serve exited with code -15", h.log())
        self.assertNotIn("restarting in", h.log())

    def test_given_a_keeper_that_gave_up_when_the_address_was_moved_then_it_reports_the_move_instead(self):
        h = Harness(self, settings_json())
        h.keeper.gave_up = "serve exited quickly 6 times in a row (last: exit 78)"
        write(h.root, "backend_migration.json", migration_json())
        h.step()
        self.assertEqual(sk.MOVED, h.status()["state"])
        self.assertEqual([], h.spawned)

    def test_given_a_move_runs_when_stepped_then_the_keeper_waits_and_starts_serve_once_it_is_rolled_back(self):
        h = Harness(self, settings_json())
        write(h.root, "backend_migration.json", migration_json(state="running", started_at=h.t))
        h.step()
        self.assertEqual(([], sk.MOVING), (h.spawned, h.status()["state"]))
        write(h.root, "backend_migration.json", migration_json(state="rolled_back", started_at=h.t))
        h.step(advance=sk.SCAN_POLL_S)
        self.assertEqual(1, len(h.spawned))
        self.assertEqual(("managed", None), (h.status()["state"], h.status()["note"]))
        self.assertIn("keeping serve running again", h.log())

    def test_given_a_move_of_another_port_when_stepped_then_the_keeper_starts_serve_as_usual(self):
        h = Harness(self, settings_json())
        write(h.root, "backend_migration.json", migration_json(old_address="127.0.0.1:9119"))
        h.step()
        self.assertEqual(1, len(h.spawned))

class RunTests(unittest.TestCase):
    def test_given_a_non_gateway_process_when_start_is_called_then_no_keeper_thread_starts(self):
        started = []
        self.assertIsNone(sk.start("/root", argv=["hermes", "serve"], thread=lambda **k: started.append(k)))
        self.assertEqual([], started)

    def test_given_the_gateway_when_start_is_called_then_one_daemon_thread_runs_the_keeper(self):
        started = []

        class T:
            def __init__(self, **k):
                started.append(k)

            def start(self):
                started.append("started")

        keeper = sk.start("/root", argv=["hermes", "gateway", "run"], thread=T)
        self.assertIsInstance(keeper, sk.Keeper)
        self.assertEqual(True, started[0]["daemon"])
        self.assertEqual("mercury-serve-keeper", started[0]["name"])
        self.assertEqual("started", started[1])


class LockTests(unittest.TestCase):
    def test_given_one_holder_when_a_second_tries_the_machine_lock_then_it_is_refused_until_the_first_lets_go(self):
        with tempfile.TemporaryDirectory() as root:
            path = os.path.join(root, "mercury", "serve-keeper.lock")
            first = sk.acquire_lock(path)
            self.assertIsNotNone(first)
            self.assertIsNone(sk.acquire_lock(path))
            sk.release_lock(first)
            again = sk.acquire_lock(path)
            self.assertIsNotNone(again)
            sk.release_lock(again)


if __name__ == "__main__":
    unittest.main()
