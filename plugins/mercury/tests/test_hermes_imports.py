"""The plugin's imports of Hermes modules still resolve against the installed Hermes.

The plugin reaches into Hermes's private modules (``bots.dm_chain``, ``bots.roster_probe``, ``tools.message_agent_tool``,
``hermes_cli.dashboard_procs`` and others), which move between Hermes releases. Every such import is lazy and guarded, so
a moved one degrades a feature instead of failing the plugin load: which makes a break silent. This check names each
``from X import Y`` / ``import X`` of a Hermes module that no longer resolves.

It runs the imports in a child process on Hermes's own interpreter and dependencies, never in the test process (importing
Hermes here would mix its packages into the other tests). It is skipped when no Hermes install can be found. Point it at
one with ``HERMES_AGENT_ROOT`` (the checkout) and, optionally, ``HERMES_PYTHON`` (the interpreter that runs it).
"""

import ast
import glob
import json
import os
import subprocess
import sys
import tempfile
import unittest

PLUGIN_DIR = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))


def hermes_root():
    """The Hermes checkout to check against, or None."""
    named = os.environ.get("HERMES_AGENT_ROOT")
    candidates = [named] if named else []
    local = os.environ.get("LOCALAPPDATA")
    if local:
        candidates.append(os.path.join(local, "hermes", "hermes-agent"))
    candidates += [os.path.join(os.path.expanduser("~"), ".hermes", "hermes-agent"), "/opt/hermes/hermes-agent"]
    for path in candidates:
        if path and os.path.isfile(os.path.join(path, "hermes_constants.py")):
            return os.path.abspath(path)
    return None


def _venv_python(venv):
    for rel in (("Scripts", "python.exe"), ("bin", "python3"), ("bin", "python")):
        path = os.path.join(venv, *rel)
        if os.path.isfile(path):
            return path
    return None


def hermes_python(root):
    """The interpreter whose packages Hermes runs on: ``HERMES_PYTHON``, the dependency environment Hermes's package
    manager committed (read-only: ``pm.environments.committed_venv``), else a ``venv``/``.venv`` in the checkout."""
    if os.environ.get("HERMES_PYTHON"):
        return os.environ["HERMES_PYTHON"]
    probe = ("import sys; sys.path.insert(0, sys.argv[1]); from pathlib import Path; "
             "from pm.environments import committed_venv; print(committed_venv(Path(sys.argv[1])) or '')")
    try:
        done = subprocess.run([sys.executable, "-I", "-c", probe, root], capture_output=True, text=True, timeout=60)
        venv = done.stdout.strip().splitlines()[-1] if done.returncode == 0 and done.stdout.strip() else ""
    except (OSError, subprocess.SubprocessError):
        venv = ""
    for candidate in (venv, os.path.join(root, "venv"), os.path.join(root, ".venv")):
        if candidate and (python := _venv_python(candidate)):
            return python
    return None


def hermes_packages(root):
    """The top-level names Hermes's checkout provides (packages and modules), so only its imports are checked."""
    names = set()
    for entry in os.listdir(root):
        path = os.path.join(root, entry)
        if entry.endswith(".py"):
            names.add(entry[:-3])
        elif os.path.isfile(os.path.join(path, "__init__.py")):
            names.add(entry)
    return names


def plugin_imports(packages):
    """``{(module, name_or_None): ["file.py:line", ...]}`` for every absolute import of a Hermes module in the plugin's own
    code (not its tests), wherever it sits: the plugin imports Hermes lazily inside functions."""
    found = {}
    for path in sorted(glob.glob(os.path.join(PLUGIN_DIR, "*.py"))):
        with open(path, encoding="utf-8") as f:
            tree = ast.parse(f.read(), path)
        where = os.path.basename(path)
        for node in ast.walk(tree):
            if isinstance(node, ast.Import):
                pairs = [(alias.name, None) for alias in node.names]
            elif isinstance(node, ast.ImportFrom) and node.level == 0 and node.module:
                pairs = [(node.module, alias.name) for alias in node.names]
            else:
                continue
            for module, name in pairs:
                if module.split(".")[0] in packages:
                    found.setdefault((module, name), []).append("%s:%d" % (where, node.lineno))
    return found


# Runs in the child: imports each pair and reports the ones that fail, with the reason.
_PROBE = r"""
import importlib, importlib.util, json, os, sys
root, pairs = sys.argv[1], json.loads(sys.stdin.read())
sys.path.insert(0, root)
failed = {}
for module, name in pairs:
    key = module if name is None else "from %s import %s" % (module, name)
    try:
        if name is None:
            # A bare import may be there for its side effects (`import hermes_bootstrap` prepares and can relaunch a
            # launch): finding it is enough, running it is not this check's business.
            if importlib.util.find_spec(module) is None:
                raise ImportError("No module named %r" % module)
            continue
        mod = importlib.import_module(module)
        if not hasattr(mod, name):
            try:
                importlib.import_module(module + "." + name)   # `from pkg import submodule`
            except ImportError:
                raise ImportError("%s has no attribute %r" % (module, name))
    except BaseException as exc:
        failed[key] = "%s: %s" % (type(exc).__name__, exc)
print("PROBE-RESULT " + json.dumps(failed))
"""


def check(root, python, imports):
    """``{import statement: reason}`` of the imports that fail under ``python`` against ``root``."""
    pairs = sorted(imports, key=lambda p: (p[0], p[1] or ""))
    # A throwaway home: whatever a module touches while it loads lands there, never in the person's Hermes home.
    with tempfile.TemporaryDirectory() as home:
        env = {k: v for k, v in os.environ.items() if k not in ("PYTHONPATH", "PYTHONHOME", "VIRTUAL_ENV")}
        env["HERMES_HOME"] = home
        done = subprocess.run([python, "-c", _PROBE, root], input=json.dumps(pairs), capture_output=True, text=True,
                              timeout=300, cwd=root, env=env)
    line = next((l for l in done.stdout.splitlines() if l.startswith("PROBE-RESULT ")), None)
    if line is None:
        raise AssertionError("the import probe did not finish (exit %s): %s" % (done.returncode, done.stderr[-2000:]))
    return json.loads(line[len("PROBE-RESULT "):])


class HermesImportsTest(unittest.TestCase):
    def test_the_scan_finds_the_plugins_private_hermes_imports(self):
        # Given: the packages a Hermes checkout provides (no install needed for this part)
        packages = {"bots", "tools", "hermes_cli", "hermes_constants", "agent", "persistence_assembly", "hermes_bootstrap"}

        # When
        found = plugin_imports(packages)

        # Then: the lazy imports inside functions are found, and stdlib and the plugin's own imports are not
        self.assertIn(("bots.dm_chain", "send_gated"), found)
        self.assertIn(("tools.message_agent_tool", "_envelope"), found)
        self.assertIn(("hermes_cli", "dashboard_procs"), found)
        self.assertIn(("hermes_bootstrap", None), found)
        self.assertTrue(all(m.split(".")[0] in packages for m, _ in found))

    def test_every_hermes_import_resolves_against_the_installed_hermes(self):
        # Given
        root = hermes_root()
        if root is None:
            self.skipTest("no Hermes checkout found (set HERMES_AGENT_ROOT)")
        python = hermes_python(root)
        if python is None:
            self.skipTest("no interpreter with Hermes's dependencies found for %s (set HERMES_PYTHON)" % root)
        imports = plugin_imports(hermes_packages(root))

        # When
        failed = check(root, python, imports)

        # Then
        where = {(m if n is None else "from %s import %s" % (m, n)): ", ".join(at) for (m, n), at in imports.items()}
        self.assertEqual({}, failed, "Hermes imports that no longer resolve against %s:\n%s" % (
            root, "\n".join("  %s  (%s)\n    %s" % (key, where.get(key, "?"), why) for key, why in sorted(failed.items()))))


class DegradesWhenHermesMovesTest(unittest.TestCase):
    """A moved Hermes module turns a feature off with a logged reason; it never breaks the plugin."""

    def setUp(self):
        from . import support  # noqa: F401  (puts the plugin on the path as the package ``mercury``)

    def test_agent_message_names_the_missing_module_once_and_refuses(self):
        # Given
        from unittest import mock
        from mercury import agent_message
        agent_message.Hermes._warned = False

        # When
        with mock.patch.dict(sys.modules, {"bots.dm_chain": None}), self.assertLogs("mercury.agent_message", "WARNING") as logs:
            first = agent_message.Hermes.load()
            second = agent_message.Hermes.load()

        # Then
        self.assertEqual((None, None), (first, second))
        self.assertEqual(1, len(logs.records))
        self.assertIn("bots.dm_chain", logs.output[0])

    def test_serve_refresh_finds_hermes_folder_without_project_root_str(self):
        # Given: no _startup_fast (an older or newer Hermes), only the hermes_cli package
        import types
        from unittest import mock
        from mercury import serve_refresh
        package = types.ModuleType("hermes_cli")
        package.__file__ = os.path.join(os.sep, "opt", "hermes-agent", "hermes_cli", "__init__.py")

        # When
        with mock.patch.dict(sys.modules, {"hermes_cli": package, "hermes_cli._startup_fast": None}):
            found = serve_refresh._hermes_dir()

        # Then
        self.assertEqual(os.path.abspath(os.path.join(os.sep, "opt", "hermes-agent")), found)


if __name__ == "__main__":
    # `python test_hermes_imports.py --list`: each Hermes import and whether it resolves, for a report.
    if sys.argv[1:] == ["--list"]:
        root = hermes_root()
        python = root and hermes_python(root)
        if not python:
            sys.exit("no Hermes install found")
        imports = plugin_imports(hermes_packages(root))
        failed = check(root, python, imports)
        for (module, name), at in sorted(imports.items(), key=lambda kv: (kv[0][0], kv[0][1] or "")):
            key = module if name is None else "from %s import %s" % (module, name)
            print("%-4s %s  (%s)%s" % ("FAIL" if key in failed else "ok", key, ", ".join(at),
                                       "\n       " + failed[key] if key in failed else ""))
        sys.exit(1 if failed else 0)
    unittest.main()
