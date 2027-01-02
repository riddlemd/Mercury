"""Brings back a Hermes ``serve``/``dashboard`` that an update left running old code.

``hermes update`` restarts gateways, services and Desktop-owned backends, but a backend someone started by hand
(``hermes serve --host ...`` for a remote Mercury) is left to "its owner": the update files a reminder in
``<root home>/serve_restart_pending/`` and moves on. That process keeps the modules it loaded before the update, and the
first route that imports a module added since (``/api/skills`` after a ``utils.files`` change) fails with an ImportError,
so Mercury sees 500s until someone restarts it by hand.

This runs in the default profile's gateway, which the update did restart onto the new code. A minute after it starts,
then every ten minutes, it reads the reminders Hermes filed and, for each backend Hermes itself says is still the
pre-update process, stops it and starts it again with the launch arguments Hermes recorded for it in its spawn ledger
(the "respawn-argv" restart the update describes but defers). Nothing else is touched: no reminder, or a process Hermes
can't vouch for, means nothing is done. A unit-owned backend (systemd) is left to its unit. When the serve
keeper is on (``mercury/serve.json``), it only stops the old process: the keeper starts the new one. One machine-wide lock keeps
two gateways from doing it at once. What happened goes to ``<root home>/mercury/serve-refresh.log``.

Turn it off with ``MERCURY_SERVE_REFRESH=0`` in the default profile's environment.
"""

import glob
import json
import logging
import os
import shlex
import subprocess
import sys
import threading
import time

FIRST_CHECK_AFTER = 60.0
CHECK_EVERY = 600.0
LOCK_STALE_AFTER = 600.0
START_GRACE = 5.0
LOG_MAX_BYTES = 256 * 1024

logger = logging.getLogger(__name__)


def _hermes_dir():
    """Hermes's own folder. ``project_root_str`` has lived in ``hermes_constants`` and now ``hermes_cli._startup_fast``;
    the folder above the ``hermes_cli`` package is the same answer on any version."""
    try:
        from hermes_cli._startup_fast import project_root_str
        return project_root_str()
    except Exception as exc:
        logger.debug("mercury serve refresh: hermes_cli._startup_fast.project_root_str unavailable (%s)", exc)
    try:
        import hermes_cli
        return os.path.dirname(os.path.dirname(os.path.abspath(hermes_cli.__file__)))
    except Exception:
        return None


class HermesProcesses:
    """What this needs from Hermes, in one place (tests replace it). Every call reads Hermes's own records: the
    reminders its update filed, its (pid, create_time) identity check, its spawn ledger, its stop and detach helpers."""

    def reminders(self, root):
        rows = []
        for path in sorted(glob.glob(os.path.join(root, "serve_restart_pending", "*.json"))):
            try:
                with open(path, encoding="utf-8-sig") as f:
                    row = json.load(f)
            except (OSError, ValueError):
                continue
            if isinstance(row, dict):
                row["_path"] = path
                rows.append(row)
        return rows

    def alive(self, pid, create_time):
        from hermes_cli.process_identity import _pid_alive_matches
        return _pid_alive_matches(pid, create_time)

    def launch_args(self, pid, create_time):
        # The process's exact command line, read as Hermes's own update restart reads it (the ledger's argv is a truncated,
        # space-joined copy without the interpreter: not something to start a process from). Only a serve/dashboard counts.
        from hermes_cli import dashboard_procs, main_dashboard
        argv = dashboard_procs._windows_cmdline_for_pid(pid) if os.name == "nt" else main_dashboard._dashboard_cmdline_for_pid(pid)
        if not argv or not any(a in ("serve", "dashboard") for a in argv[1:6]):
            return None
        return list(argv)

    def launch_cwd(self, pid):
        """The folder the process runs in (a ``python -m hermes_cli.main`` backend needs Hermes's folder), else Hermes's own."""
        try:
            import psutil
            return psutil.Process(pid).cwd()
        except Exception:
            return _hermes_dir()

    def stop(self, pid):
        from hermes_cli import dashboard_procs
        killed, failed = [], []
        if os.name == "nt":
            dashboard_procs._kill_pids_windows([pid], killed, failed)
        else:
            dashboard_procs._kill_pids_posix([pid], killed, failed)
        return pid in killed and not failed

    def start(self, argv, root, cwd=None):
        from hermes_cli import _subprocess_compat as compat
        from hermes_cli.main_dashboard import _respawnable_command_for_current_install
        command = _respawnable_command_for_current_install(list(argv))
        if "dashboard" in command and "--no-open" not in command:
            command = [*command, "--no-open"]
        # The gateway's own environment belongs to its profile: the backend gets the root home back (a -p in its
        # arguments still picks its profile), and none of the markers that would make Hermes think a client owns it.
        env = dict(os.environ)
        env["HERMES_HOME"] = root
        for key in ("HERMES_PARENT_PID", "HERMES_SPAWN", "HERMES_PROFILE"):
            env.pop(key, None)
        log_path = os.path.join(root, "logs", "dashboard-restart.log")
        os.makedirs(os.path.dirname(log_path), exist_ok=True)
        with open(log_path, "ab") as log:
            proc = compat.popen_detached(command, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                                         close_fds=True, env=env, cwd=cwd if cwd and os.path.isdir(cwd) else None)
        time.sleep(START_GRACE)
        return proc.poll() is None, command


class Refresher:
    def __init__(self, root, hermes=None, sleep=time.sleep, now=time.time):
        self.root = root
        self.hermes = hermes or HermesProcesses()
        self._sleep = sleep
        self._now = now

    def _log(self, text):
        path = os.path.join(self.root, "mercury", "serve-refresh.log")
        try:
            os.makedirs(os.path.dirname(path), exist_ok=True)
            if os.path.exists(path) and os.path.getsize(path) > LOG_MAX_BYTES:
                os.replace(path, path + ".1")
            with open(path, "a", encoding="utf-8") as f:
                f.write("%s %s\n" % (time.strftime("%Y-%m-%dT%H:%M:%S", time.localtime(self._now())), text))
        except OSError:
            pass
        logger.info("mercury serve refresh: %s", text)

    def _lock(self):
        path = os.path.join(self.root, "mercury", "serve-refresh.lock")
        try:
            os.makedirs(os.path.dirname(path), exist_ok=True)
            try:
                if self._now() - os.path.getmtime(path) > LOCK_STALE_AFTER:
                    os.remove(path)
            except OSError:
                pass
            fd = os.open(path, os.O_CREAT | os.O_EXCL | os.O_WRONLY)
            os.write(fd, str(os.getpid()).encode())
            os.close(fd)
            return path
        except OSError:
            return None

    def once(self):
        """One pass over Hermes's reminders; returns what was done (for tests and the log)."""
        rows = self.hermes.reminders(self.root)
        if not rows:
            return []
        lock = self._lock()
        if lock is None:
            return []
        done = []
        try:
            for row in rows:
                done.append(self._one(row))
        finally:
            try:
                os.remove(lock)
            except OSError:
                pass
        return [d for d in done if d]

    def _one(self, row):
        pid, created, kind = row.get("pid"), row.get("create_time"), row.get("kind", "serve")
        label = "%s [%s] pid %s" % (kind, row.get("profile", "default"), pid)
        if not isinstance(pid, int) or pid <= 0 or pid == os.getpid():
            return None
        if row.get("restart"):
            return None  # a systemd unit owns it: restarting it is the unit's job (and may need root)
        alive = self.hermes.alive(pid, created)
        if alive is False:
            self._forget(row)
            return "gone: " + label
        if alive is not True:
            return None  # Hermes can't say it is the same process: never stop what it can't vouch for
        argv = self.hermes.launch_args(pid, created)
        if not argv:
            self._log("left %s running old code: Hermes recorded no launch arguments for it" % label)
            return "no-args: " + label
        cwd = self.hermes.launch_cwd(pid)
        if not self.hermes.stop(pid):
            self._log("couldn't stop %s (still running old code)" % label)
            return "stop-failed: " + label
        if self._keeper_on():
            # The serve keeper (serve_keeper.py) starts a serve within seconds of none running: a second start here would race it.
            self._forget(row)
            self._log("stopped %s (old code); the serve keeper starts it again" % label)
            return "stopped-for-keeper: " + label
        for attempt in (1, 2):
            started, command = self.hermes.start(argv, self.root, cwd)
            if started:
                self._forget(row)
                self._log("restarted %s on the updated code: %s" % (label, shlex.join(command)))
                return "restarted: " + label
            if attempt == 1:
                self._sleep(3.0)
        self._log("stopped %s but it didn't start again; start it by hand: %s" % (label, shlex.join(argv)))
        return "start-failed: " + label

    def _keeper_on(self):
        try:
            with open(os.path.join(self.root, "mercury", "serve.json"), encoding="utf-8-sig") as f:
                return json.load(f).get("enabled") is True
        except (OSError, ValueError, AttributeError):
            return False

    def _forget(self, row):
        try:
            os.remove(row["_path"])
        except (KeyError, OSError):
            pass

    def run_forever(self):
        self._sleep(FIRST_CHECK_AFTER)
        while True:
            try:
                self.once()
            except ImportError as exc:
                # A Hermes helper this relies on moved (they are private): say which, instead of failing silently.
                logger.warning("mercury serve refresh skipped: a Hermes module it needs is missing (%s)", exc)
            except Exception as exc:  # never let a check take the gateway down
                logger.debug("mercury serve refresh failed: %s", exc, exc_info=True)
            self._sleep(CHECK_EVERY)


def should_watch(own_home, root_home, argv=None, environ=None):
    """Only the default profile's gateway watches: one process per machine, and one that an update restarts. A serve or
    dashboard process never does (it may be the one running old code), nor does anything that opted out."""
    environ = os.environ if environ is None else environ
    argv = sys.argv if argv is None else argv
    if str(environ.get("MERCURY_SERVE_REFRESH", "1")).strip().lower() in ("0", "false", "no", "off"):
        return False
    if any(a in ("serve", "dashboard") for a in argv[1:4]):
        return False
    try:
        return os.path.normcase(os.path.realpath(own_home)) == os.path.normcase(os.path.realpath(root_home))
    except (OSError, ValueError, TypeError):
        return False


_started = False
_started_lock = threading.Lock()


def start(root):
    """Starts the watcher once per process (register() may run more than once)."""
    global _started
    with _started_lock:
        if _started:
            return False
        _started = True
    threading.Thread(target=Refresher(root).run_forever, name="mercury-serve-refresh", daemon=True).start()
    return True
