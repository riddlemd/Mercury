"""The serve keeper: keeps ``hermes serve`` running on this machine for Mercury, as set in ``<root>/mercury/serve.json``.

Hermes supervises the gateway (launchd, systemd, a Windows task) but nothing supervises ``hermes serve``, the backend Mercury reaches
a machine through: after a reboot or a crash it stays down until someone starts it. So the gateway, which does come back, brings it
back: this module runs in one background thread of the gateway process (never in ``hermes serve`` or a CLI chat, which load plugins
too) and, while ``serve.json`` says ``enabled``:

* takes a machine-wide lock (``mercury/serve-keeper.lock``), so one keeper acts however many profiles load this plugin;
* leaves alone a serve it didn't start (a launchd job, a person) and records it as ``external``; Hermes allows one serve per
  machine (``gateway/host_rendezvous.py``), so a second one would only attach to it or be refused;
* otherwise starts ``hermes -p default serve --host <host> --port <port> --skip-build`` detached, output to ``logs/mercury-serve.log``,
  after waiting (bounded) for ``host`` to be on a local interface when ``wait_for_address`` is set;
* starts it again when it exits, with a growing pause, and gives up after repeated quick failures until the settings change;
* adopts a serve on its own address that it ran before (``hermes update`` restarts serves by their argv; a gateway restart on macOS
  leaves the detached child running), instead of starting a second one;
* starts nothing once ``hermes gateway migrate --backends`` has moved its address to the gateway's Webapp listener (Hermes's record of the
  move, ``backend_migration.json`` in the home, says ``done``), and waits while such a move runs: serve there would only be refused.

The token: serve reads ``HERMES_DASHBOARD_SESSION_TOKEN=file:<path>`` itself (``hermes_cli/web_server_session_token.py``), so the
keeper hands serve the token file's PATH and never reads, logs or stores the token. Status for Mercury goes to
``mercury/serve-status.json``. Standard library only. See docs/serve-keeper.md in the Mercury repo.
"""

import collections
import datetime
import ipaddress
import json
import logging
import os
import socket
import stat
import subprocess
import sys
import threading
import time

SETTINGS_NAME = "serve.json"
STATUS_NAME = "serve-status.json"
LOCK_NAME = "serve-keeper.lock"
LOG_NAME = "mercury-serve.log"
TOKEN_ENV = "HERMES_DASHBOARD_SESSION_TOKEN"

POLL_S = 5
SCAN_POLL_S = 15
SETTINGS_POLL_S = 15
PASSIVE_POLL_S = 60
WAIT_POLL_S = 5
WAIT_LIMIT_S = 600
FIRST_BACKOFF_S = 5
MAX_BACKOFF_S = 300
QUICK_EXIT_S = 60
MAX_QUICK_FAILURES = 6
# A serve someone else ran may be on its way back (launchd's KeepAlive waits up to 30 s); starting ours first would race it.
EXTERNAL_GRACE_S = 30

# Hermes's record of a backend move (``hermes gateway migrate --backends``; hermes_cli/gateway_migrate_backends_apply.py
# MANIFEST_NAME), one per home it moved: the root home for the default profile, ``profiles/<name>`` for a named one.
MIGRATION_NAME = "backend_migration.json"
# A move that says ``running`` for longer than this died half-way (Hermes rolls it back on its next run); the keeper stops waiting on it.
MIGRATION_RUN_HOLD_S = 3600
MOVED = "moved-to-webapp"
MOVING = "moving-to-webapp"

MODES = ("serve", "dashboard")
LOOPBACK_NAMES = ("localhost",)

# What the gateway's own environment says about the gateway, which a serve must not inherit: launchd/systemd/Windows-task markers
# make a child believe the supervisor started it (hermes_cli/gateway_runtime_start.py SUPERVISOR_MARKER_ENV), and the profile pins
# and Desktop stamps would re-scope it.
DROPPED_ENV = frozenset({
    "INVOCATION_ID", "JOURNAL_STREAM", "XPC_SERVICE_NAME", "LAUNCHD_SOCKET", "HERMES_LAUNCHD_LABEL",
    "HERMES_GATEWAY_EXTERNAL_SUPERVISOR", "HERMES_SUPERVISED_CHILD", "HERMES_S6_SUPERVISED_CHILD", "NOTIFY_SOCKET", "WATCHDOG_USEC",
    "WATCHDOG_PID", "HERMES_GATEWAY_DETACHED", "HERMES_GATEWAY_PROFILE_PIN", "HERMES_SERVE_HEADLESS", "HERMES_DESKTOP",
    "HERMES_DESKTOP_CHILD_PID", "HERMES_PROFILE", "_HERMES_GATEWAY",
})

# Windows creation flags: a new process group, a hidden console its children inherit, and out of the gateway's job object.
_CREATE_NEW_PROCESS_GROUP = 0x00000200
_CREATE_NO_WINDOW = 0x08000000
_CREATE_BREAKAWAY_FROM_JOB = 0x01000000

logger = logging.getLogger(__name__)

Settings = collections.namedtuple("Settings", "enabled host port wait_for_address token_file")


class SettingsError(ValueError):
    pass


def mercury_dir(root):
    return os.path.join(str(root), "mercury")


def parse_settings(text, root):
    """``serve.json`` as Settings; SettingsError names what's wrong. ``token_file`` comes back absolute and must lie in the home."""
    try:
        doc = json.loads(text)
    except ValueError as e:
        raise SettingsError("not JSON (%s)" % e.__class__.__name__)
    if not isinstance(doc, dict):
        raise SettingsError("not an object")
    if doc.get("version") != 1 or isinstance(doc.get("version"), bool):
        raise SettingsError("unknown version %r" % (doc.get("version"),))
    enabled = doc.get("enabled", False)
    wait = doc.get("wait_for_address", False)
    if not isinstance(enabled, bool):
        raise SettingsError("enabled must be true or false")
    if not isinstance(wait, bool):
        raise SettingsError("wait_for_address must be true or false")
    host = doc.get("host")
    # A host reaches serve's argv: no spaces and no leading dash, so it can never read as another flag.
    if not isinstance(host, str) or not host or host.startswith("-") or any(c.isspace() for c in host):
        raise SettingsError("host must be an address or name")
    port = doc.get("port")
    if not isinstance(port, int) or isinstance(port, bool) or not 0 < port < 65536:
        raise SettingsError("port must be 1-65535")
    token = doc.get("token_file")
    if token is not None:
        if not isinstance(token, str) or not token:
            raise SettingsError("token_file must be a path")
        home = os.path.realpath(str(root))
        full = os.path.realpath(token if os.path.isabs(token) else os.path.join(home, token))
        if os.path.commonpath([home, full]) != home:
            raise SettingsError("token_file must be inside the Hermes home")
        token = full
    return Settings(enabled, host, port, wait, token)


def _bare(host):
    return host.strip().strip("[]").lower()


def is_loopback(host):
    name = _bare(host)
    if name in LOOPBACK_NAMES:
        return True
    try:
        return ipaddress.ip_address(name).is_loopback
    except ValueError:
        return False


def try_bind(address):
    """True when a socket can bind to ``address`` here, which only an address on a local interface allows."""
    family = socket.AF_INET6 if ":" in address else socket.AF_INET
    try:
        with socket.socket(family, socket.SOCK_STREAM) as s:
            s.bind((address, 0))
        return True
    except OSError:
        return False


def address_present(host, resolve=socket.getaddrinfo, try_bind=try_bind):
    """Whether serve could bind ``host`` now: loopback and wildcard always; anything else once it resolves to a local address."""
    name = _bare(host)
    if is_loopback(name) or name in ("0.0.0.0", "::"):
        return True
    try:
        infos = resolve(name, None)
    except (OSError, UnicodeError):
        return False
    return any(try_bind(info[4][0]) for info in infos)


def backoff_delay(quick_failures):
    return min(FIRST_BACKOFF_S * 2 ** max(quick_failures - 1, 0), MAX_BACKOFF_S)


def _positionals(tokens):
    out, skip = [], False
    for tok in tokens:
        if skip:
            skip = False
        elif tok in ("-p", "--profile"):
            skip = True
        elif not tok.startswith("-"):
            out.append(tok)
    return out


def is_gateway_argv(argv):
    """True for the gateway's own process (``… gateway run``), the one process where the keeper belongs."""
    return _positionals(list(argv)[1:])[:2] == ["gateway", "run"]


def _is_entry(token):
    low = token.strip("\"'").replace("\\", "/").lower()
    return low.rsplit("/", 1)[-1] in ("hermes", "hermes.exe") or low.endswith("hermes_cli.main") or low.endswith("hermes_cli/main.py")


def parse_bind(command):
    """``(mode, host, port)`` of a ``hermes serve|dashboard`` command line (string or argv), or None. Fallback for when Hermes's own
    matcher can't be imported; ps prints an inline launcher bootstrap flattened, so the subcommand is the first serve/dashboard
    token after any Hermes entry token."""
    tokens = [str(t) for t in command] if isinstance(command, (list, tuple)) else str(command).split()
    mode, seen_entry, at = None, False, 0
    for i, tok in enumerate(tokens):
        if _is_entry(tok):
            seen_entry = True
        elif seen_entry and tok in MODES and (i == 0 or tokens[i - 1] not in ("-p", "--profile")):
            mode, at = tok, i
            break
    if mode is None:
        return None
    host, port = "127.0.0.1", 9119
    rest = tokens[at + 1:]
    i = 0
    while i < len(rest):
        flag, eq, value = rest[i].partition("=")
        if flag in ("--host", "--port"):
            if not eq:
                if i + 1 >= len(rest):
                    break
                value = rest[i + 1]
                i += 1
            if flag == "--host":
                host = value or host
            else:
                try:
                    port = int(value)
                except ValueError:
                    return None
        i += 1
    return mode, host, port


def classify(running, settings, adoptable):
    """What the running backends mean for the keeper: ``("adopt", pid)`` for a serve on our own address that the keeper ran
    before, ``("external", pid)`` for any other, ``("none", None)`` when nothing counts. Desktop's ``--port 0`` backends never own
    the machine (Hermes's own rule, ``_filter_dashboard_respawn_candidates``) and are ignored."""
    external = None
    for pid, mode, host, port in running:
        if port == 0:
            continue
        if adoptable and mode == "serve" and port == settings.port and _bare(host) == _bare(settings.host):
            return "adopt", pid
        if external is None:
            external = pid
    return ("external", external) if external is not None else ("none", None)


def _address_port(text):
    """The port of Hermes's ``host:port`` / ``[v6]:port`` spelling (``format_address``), or None."""
    host, sep, port = str(text or "").strip().rpartition(":")
    return int(port) if sep and host and port.isdigit() else None


def _migration_homes(root):
    yield str(root)
    profiles = os.path.join(str(root), "profiles")
    try:
        names = sorted(os.listdir(profiles))
    except OSError:
        return
    for name in names:
        path = os.path.join(profiles, name)
        if os.path.isdir(path):
            yield path


def _read_migration(home):
    try:
        with open(os.path.join(home, MIGRATION_NAME), encoding="utf-8-sig") as f:
            doc = json.load(f)
    except (OSError, ValueError):
        return None
    return doc if isinstance(doc, dict) else None


def backend_move(root, port, now):
    """Whether a backend move took or is taking ``port`` for the gateway's Webapp listener: ``(MOVED, record)`` when a finished move's
    old address has that port, ``(MOVING, record)`` while a move of it runs (an apply stops the old serve, a restore starts it again:
    a serve the keeper started then would race Hermes), ``(None, None)`` otherwise (no record, restored, rolled back, another port).

    Only the port is compared: Hermes runs one backend per machine (``gateway/host_rendezvous.py``), so once the Webapp answers on the
    port, a serve there on any address would only attach to it or be refused (exit 78)."""
    moving = None
    for home in _migration_homes(root):
        record = _read_migration(home)
        if record is None:
            continue
        old = _address_port(record.get("old_address"))
        dial = record.get("dial")
        if old is None and isinstance(dial, dict) and isinstance(dial.get("old_port"), int):
            old = dial["old_port"]
        if old != port:
            continue
        state = record.get("state")
        if state == "done":
            return MOVED, record
        started = record.get("started_at")
        if state == "running" and isinstance(started, (int, float)) and now - started < MIGRATION_RUN_HOLD_S:
            moving = moving or record
    return (MOVING, moving) if moving is not None else (None, None)


def build_command(settings, launcher=None, interpreter=None):
    """The serve command: the root profile's serve (one serve multiplexes every profile), on Mercury's address, with no UI build."""
    args = ["-p", "default", "serve", "--host", settings.host, "--port", str(settings.port), "--skip-build"]
    if launcher is not None:
        return list(launcher(args))
    return [interpreter or sys.executable, "-m", "hermes_cli.main", *args]


def build_env(environ, root, token_file):
    env = {k: v for k, v in environ.items() if k not in DROPPED_ENV and k != TOKEN_ENV}
    env["HERMES_HOME"] = str(root)
    if token_file:
        env[TOKEN_ENV] = "file:" + token_file
    return env


def check_token_file(path):
    """None when serve can read its token from ``path``; else why not. Tightens a POSIX file others can read to owner-only."""
    try:
        info = os.stat(path)
    except FileNotFoundError:
        return "token file %s is missing" % path
    except OSError as e:
        return "token file %s can't be read (%s)" % (path, e.__class__.__name__)
    if not stat.S_ISREG(info.st_mode):
        return "token file %s is not a file" % path
    if info.st_size == 0:
        return "token file %s is empty" % path
    if os.name != "nt" and stat.S_IMODE(info.st_mode) & 0o077:
        try:
            os.chmod(path, 0o600)
        except OSError as e:
            return "token file %s is readable by others and couldn't be made private (%s)" % (path, e.__class__.__name__)
    return None


def popen_options(windows, breakaway=True):
    if not windows:
        return {"start_new_session": True}
    flags = _CREATE_NEW_PROCESS_GROUP | _CREATE_NO_WINDOW
    return {"creationflags": flags | _CREATE_BREAKAWAY_FROM_JOB if breakaway else flags}


def spawn_detached(cmd, env, log_path):
    os.makedirs(os.path.dirname(log_path), exist_ok=True)
    windows = os.name == "nt"
    with open(log_path, "ab") as log:
        kwargs = dict(env=env, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT, close_fds=True)
        try:
            return subprocess.Popen(cmd, **kwargs, **popen_options(windows))
        except OSError as e:
            # A job that forbids breakaway (Task Scheduler) refuses with access denied; the child then stays in that job.
            if not windows or getattr(e, "winerror", None) != 5:
                raise
            return subprocess.Popen(cmd, **kwargs, **popen_options(windows, breakaway=False))


def _ps_rows():
    if os.name == "nt":
        script = "Get-CimInstance Win32_Process | ForEach-Object { \"$($_.ProcessId) $($_.CommandLine)\" }"
        out = subprocess.run(["powershell", "-NoProfile", "-Command", script], capture_output=True, text=True, timeout=20,
                             creationflags=_CREATE_NO_WINDOW).stdout
    else:
        out = subprocess.run(["ps", "-A", "-o", "pid=,command="], capture_output=True, text=True, timeout=10).stdout
    for line in out.splitlines():
        parts = line.strip().split(None, 1)
        if len(parts) == 2 and parts[0].isdigit():
            yield int(parts[0]), parts[1]


def hermes_scan():
    """``[(pid, mode, host, port)]`` of running serve/dashboard backends, found the way ``hermes serve --status``, ``--stop`` and
    ``hermes update`` find them (process table plus Hermes's spawn ledger); the plugin's own ps matcher when that can't load."""
    try:
        from hermes_cli.dashboard_procs import _scan_dashboard_processes
        from hermes_cli.main_dashboard import _parse_dashboard_runtime
    except Exception as exc:
        logger.debug("mercury serve keeper: Hermes's process scan unavailable (%s); using the plugin's own", exc)
        rows = []
        for pid, cmd in _ps_rows():
            bind = parse_bind(cmd)
            if bind and pid != os.getpid():
                rows.append((pid, *bind))
        return rows
    rows = []
    for pid, cmd in _scan_dashboard_processes():
        runtime = _parse_dashboard_runtime(cmd)
        if runtime:
            rows.append((pid, *runtime))
    return rows


def _hermes_launcher():
    try:
        from hermes_cli.chat_launch import hermes_command  # public plugin API: the argv that runs this install
        return hermes_command
    except Exception as exc:
        logger.debug("mercury serve keeper: hermes_cli.chat_launch.hermes_command unavailable (%s)", exc)
        return None


def acquire_lock(path):
    """An open, exclusively locked handle on ``path``, or None when another holder has it. flock and msvcrt locks belong to the open
    file, so a second try in the same process (another profile's copy of this plugin) is refused too."""
    os.makedirs(os.path.dirname(path), exist_ok=True)
    handle = open(path, "a+b")
    try:
        if os.name == "nt":
            import msvcrt
            handle.seek(0)
            msvcrt.locking(handle.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(handle.fileno(), fcntl.LOCK_EX | fcntl.LOCK_NB)
        return handle
    except OSError:
        handle.close()
        return None


def release_lock(handle):
    try:
        if os.name == "nt":
            import msvcrt
            handle.seek(0)
            msvcrt.locking(handle.fileno(), msvcrt.LK_UNLCK, 1)
        else:
            import fcntl
            fcntl.flock(handle.fileno(), fcntl.LOCK_UN)
    finally:
        handle.close()


def exit_reason(code):
    if code == 0:
        return "exit 0 (it found another serve already running and attached to it)"
    if code == 78:
        return "exit 78 (Hermes refused: another backend owns this machine, or the settings conflict)"
    return "exit %s" % code


class Keeper:
    """One decision per ``step()``; ``run()`` loops it in the keeper thread. Every outside effect is a constructor argument."""

    def __init__(self, root, scan=hermes_scan, spawn=spawn_detached, address_ok=address_present, now=time.time, pid=None,
                 lock=acquire_lock, launcher=None, environ=None, move=backend_move):
        self.root = str(root)
        self._scan, self._spawn, self._address_ok, self._now, self._lock, self._move = scan, spawn, address_ok, now, lock, move
        self._pid = os.getpid() if pid is None else pid
        self._launcher = launcher if launcher is not None else _hermes_launcher()
        self._environ = environ if environ is not None else os.environ
        self.settings = None
        self._stamp = None
        self._lock_handle = None
        self._passive_logged = False
        self.state = "idle"
        self.child = None
        self.child_started = 0.0
        self.adopted = None
        self.external = None
        self.external_gone = None
        self.quick_failures = 0
        self.next_start = 0.0
        self.wait_started = None
        self.gave_up = None
        self.last_exit = None
        self.last_error = None
        self.note = None
        self.ran_before = self._prior_status_managed_address()
        self._written = None

    # -- files -------------------------------------------------------------------------------------------------------------

    def _path(self, name):
        return os.path.join(mercury_dir(self.root), name)

    def _log_path(self):
        return os.path.join(self.root, "logs", LOG_NAME)

    def _log(self, message):
        logger.info("serve keeper: %s", message)
        try:
            os.makedirs(os.path.dirname(self._log_path()), exist_ok=True)
            stamp = datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S")
            with open(self._log_path(), "a", encoding="utf-8") as f:
                f.write("%s [mercury keeper] %s\n" % (stamp, message))
        except OSError:
            pass

    def _prior_status_managed_address(self):
        try:
            with open(self._path(STATUS_NAME), encoding="utf-8") as f:
                doc = json.load(f)
        except (OSError, ValueError):
            return None
        if isinstance(doc, dict) and doc.get("state") in ("managed", "restarting", "off") and isinstance(doc.get("port"), int):
            return _bare(str(doc.get("host") or "")), doc["port"]
        return None

    def _write_status(self):
        s = self.settings
        doc = {
            "version": 1, "state": self.state, "keeper_pid": self._pid,
            "serve_pid": self.child.pid if self.child is not None else (self.adopted or self.external),
            "host": s.host if s else None, "port": s.port if s else None,
            "last_exit": self.last_exit, "last_error": self.last_error,
            "note": self.note if self.state in (MOVED, MOVING) else None,
            "next_try_in": max(int(round(self.next_start - self._now())), 0) if self.state == "restarting" else None,
        }
        if doc == self._written:
            return
        self._written = dict(doc)
        doc["updated_at"] = datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        path = self._path(STATUS_NAME)
        try:
            os.makedirs(os.path.dirname(path), exist_ok=True)
            tmp = path + ".tmp"
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(doc, f, indent=2)
            os.replace(tmp, path)
        except OSError as e:
            logger.warning("serve keeper: status not written (%s)", e.__class__.__name__)

    # -- settings ----------------------------------------------------------------------------------------------------------

    def _read_settings(self):
        """Re-reads serve.json when its stamp changes; a change clears a give-up, so Mercury rewriting the file is a retry."""
        path = self._path(SETTINGS_NAME)
        try:
            info = os.stat(path)
            stamp = (info.st_mtime_ns, info.st_size)
        except OSError:
            stamp = None
        if stamp == self._stamp:
            return
        self._stamp = stamp
        self.gave_up, self.quick_failures, self.wait_started, self.next_start = None, 0, None, 0.0
        if stamp is None:
            if self.settings is not None and self.settings.enabled:
                self._log("serve.json removed: no longer keeping serve running")
                self._switch_off()
            self.settings = None
            return
        try:
            with open(path, encoding="utf-8") as f:
                self.settings = parse_settings(f.read(), self.root)
        except (OSError, SettingsError) as e:
            self.settings = Settings(True, None, None, False, None)
            self._give_up("serve.json: %s" % e)
            return
        s = self.settings
        self._log("settings: %s on %s:%s%s" % ("keep serve running" if s.enabled else "off", s.host, s.port,
                                              ", waiting for the address" if s.wait_for_address else ""))
        if not s.enabled:
            self._switch_off()

    def _switch_off(self):
        # Serve stays up: cutting it would cut the very connection Mercury uses to switch the keeper back on.
        if self._lock_handle is not None:
            self.state = "off"
            self._write_status()

    # -- decisions ---------------------------------------------------------------------------------------------------------

    def _give_up(self, reason):
        self.gave_up = reason
        self.last_error = reason
        self.state = "gave-up"
        self._log("gave up: %s; trying again when Mercury changes the settings or the gateway starts again" % reason)

    def _after_exit(self, ran, code):
        self.last_exit = code
        self.quick_failures = self.quick_failures + 1 if ran < QUICK_EXIT_S else 1
        if self.quick_failures >= MAX_QUICK_FAILURES:
            self._give_up("serve exited quickly %d times in a row (last: %s)" % (self.quick_failures, self.last_error))
            return
        delay = backoff_delay(self.quick_failures)
        self.next_start = self._now() + delay
        self.state = "restarting"
        self._log("restarting in %d s" % delay)

    def _reap(self):
        """Notices our own serve's exit (and reaps it, so it never lingers as a zombie)."""
        if self.child is None or self.child.poll() is None:
            return False
        code, ran = self.child.returncode, self._now() - self.child_started
        self._log("serve exited with code %s after %d s" % (code, ran))
        self.last_error = exit_reason(code)
        self.child = None
        return ran, code

    def step(self):
        self._read_settings()
        s = self.settings
        if s is None or not s.enabled:
            if self.child is not None:
                self._reap()
            return SETTINGS_POLL_S
        if self._lock_handle is None:
            self._lock_handle = self._lock(self._path(LOCK_NAME))
            if self._lock_handle is None:
                if not self._passive_logged:
                    logger.info("serve keeper: another gateway process keeps serve running")
                    self._passive_logged = True
                return PASSIVE_POLL_S
        try:
            return self._decide(s)
        finally:
            self._write_status()

    def _held_by_move(self, s):
        """True while a backend move holds the keeper's port (see backend_move); says so once per change and clears the failures and
        give-up that came before it, so an undone move starts over cleanly."""
        kind, record = self._move(self.root, s.port, self._now()) if s.port else (None, None)
        if kind is None:
            if self.state in (MOVED, MOVING):
                self._log("the gateway's Webapp no longer holds %s:%s (the move was undone or rolled back): keeping serve running again"
                          % (s.host, s.port))
                self.state, self.note = "idle", None
            return False
        address = record.get("old_address") or "%s:%s" % (s.host, s.port)
        if kind == MOVED:
            note = ("the gateway's Webapp listener serves %s since hermes gateway migrate --backends moved it there, so serve isn't needed"
                    " and the keeper starts none" % address)
        else:
            note = "a move of %s to the gateway's Webapp listener is running; the keeper starts nothing until it ends" % address
        if self.state != kind:
            self._log(note)
        self.state, self.note = kind, note
        self.gave_up, self.last_error, self.quick_failures, self.next_start, self.wait_started = None, None, 0, 0.0, None
        self.adopted, self.external, self.external_gone = None, None, None
        return True

    def _decide(self, s):
        # Our own serve's exit is noticed first (a move stops it); only with none of ours running can a move hold the keeper.
        exited = self._reap()
        if self.child is None and self._held_by_move(s):
            return SCAN_POLL_S
        if self.gave_up:
            self.state = "gave-up"
            return SETTINGS_POLL_S
        if exited:
            self._after_exit(*exited)
            return min(max(self.next_start - self._now(), 0), POLL_S) if self.state == "restarting" else SETTINGS_POLL_S
        if self.child is not None:
            self.state = "managed"
            return POLL_S
        now = self._now()
        if now < self.next_start:
            return min(self.next_start - now, POLL_S)

        kind, pid = classify(self._scan(), s, adoptable=self.ran_before == (_bare(s.host), s.port))
        if self.adopted is not None and (kind, pid) != ("adopt", self.adopted):
            self._log("serve (pid %d) that Hermes had started again exited" % self.adopted)
            self.adopted = None
            # How long it ran is unknown, so its exit counts as after a long run: the first, shortest pause.
            self._after_exit(QUICK_EXIT_S, None)
            return min(max(self.next_start - self._now(), 0), POLL_S)
        if kind == "adopt":
            if self.adopted != pid:
                self._log("serve (pid %d) on %s:%d was started again by Hermes (update or gateway restart); watching it" % (pid, s.host, s.port))
            self.adopted, self.external, self.external_gone = pid, None, None
            self.quick_failures = 0
            self.state = "managed"
            return SCAN_POLL_S
        if kind == "external":
            if self.external != pid:
                self._log("a serve not started by Mercury runs (pid %d): leaving it alone" % pid)
            self.external, self.external_gone = pid, None
            self.state = "external"
            return SCAN_POLL_S
        if self.external is not None:
            self.external_gone = self.external_gone or now
            if now - self.external_gone < EXTERNAL_GRACE_S:
                return POLL_S
            self._log("the serve not started by Mercury (pid %d) is gone" % self.external)
            self.external, self.external_gone = None, None

        if s.wait_for_address and not self._address_ok(s.host):
            if self.wait_started is None:
                self.wait_started = now
                self._log("waiting for %s to appear on this machine (up to %d min)" % (s.host, WAIT_LIMIT_S // 60))
            if now - self.wait_started > WAIT_LIMIT_S:
                self._give_up("%s never appeared on this machine in %d min" % (s.host, WAIT_LIMIT_S // 60))
                return SETTINGS_POLL_S
            self.state = "waiting"
            return WAIT_POLL_S
        self.wait_started = None

        if s.token_file:
            problem = check_token_file(s.token_file)
            if problem:
                self._give_up(problem)
                return SETTINGS_POLL_S
        return self._start(s)

    def _start(self, s):
        cmd = build_command(s, launcher=self._launcher)
        env = build_env(self._environ, self.root, s.token_file)
        try:
            self.child = self._spawn(cmd, env, self._log_path())
        except (OSError, ValueError) as e:
            self.last_error = "couldn't start serve: %s" % e
            self._log(self.last_error)
            self._after_exit(0, None)
            return min(max(self.next_start - self._now(), 0), POLL_S) if self.state == "restarting" else SETTINGS_POLL_S
        self.child_started = self._now()
        self.ran_before = (_bare(s.host), s.port)
        self.state = "managed"
        self._log("started serve (pid %d) on %s:%d" % (self.child.pid, s.host, s.port))
        return POLL_S

    def run(self):
        while True:
            try:
                delay = self.step()
            except Exception:
                # The keeper must never take the gateway down; a bad pass is logged and the next one tries again.
                logger.exception("serve keeper: pass failed")
                delay = SETTINGS_POLL_S
            time.sleep(max(delay, 0.5))


def start(root, argv=None, thread=threading.Thread):
    """Starts the keeper thread when this process is the gateway; None elsewhere (serve, CLI chats and tests load plugins too)."""
    if not is_gateway_argv(sys.argv if argv is None else argv):
        return None
    keeper = Keeper(root)
    thread(target=keeper.run, name="mercury-serve-keeper", daemon=True).start()
    return keeper
