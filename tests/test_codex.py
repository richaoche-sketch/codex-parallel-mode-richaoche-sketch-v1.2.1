"""Exercise the Windows switch against a fresh offline Codex CLI for each mode."""
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import tomllib
import unittest


MODE = Path(__file__).resolve().parents[1] / "plugins" / "parallel-mode" / "mode.py"
CODEX = shutil.which("codex")
REQUEST = "始终主动寻找方法，在有益的情况下最多并行启动128个子代理，以更快地完成任务，无需等待明确请求，也不牺牲质量。"
BASE = "# 原有主文件\r\n保留这行本地约定。".encode()
OVERRIDE = "# 原有覆盖文件\r\n保留覆盖约定。".encode()
CONFIG = b"# keep this comment\n"
AGENT_SETTINGS = {"enabled", "max_threads", "max_concurrent_threads_per_session"}


@unittest.skipUnless(os.name == "nt" and CODEX, "requires Windows and codex on PATH")
class CodexPromptTest(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="codex-parallel-test-")
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name)
        self.cwd, self.home, scratch = root / "work", root / "独立 home", root / "tmp"
        for directory in self.cwd, self.home, scratch:
            directory.mkdir()
        # Do not pass through credentials, session IDs, or the actual user profile.
        keep = ("SystemRoot", "WINDIR", "PATH", "PATHEXT", "ComSpec")
        self.env = {key: os.environ[key] for key in keep if key in os.environ}
        self.env.update(
            CODEX_HOME=str(self.home), USERPROFILE=str(root), HOME=str(root),
            TMP=str(scratch), TEMP=str(scratch), CODEX_SANDBOX_NETWORK_DISABLED="1",
            HTTP_PROXY="http://127.0.0.1:1", HTTPS_PROXY="http://127.0.0.1:1",
            ALL_PROXY="http://127.0.0.1:1",
        )
        self.base = self.home / "AGENTS.md"
        self.override = self.home / "AGENTS.override.md"
        self.config = self.home / "config.toml"
        self.base.write_bytes(BASE)
        self.config.write_bytes(CONFIG)

    def command(self, *args):
        result = subprocess.run(
            args, cwd=self.cwd, env=self.env, stdin=subprocess.DEVNULL,
            capture_output=True, encoding="utf-8", timeout=30,
        )
        self.assertEqual(result.returncode, 0, result.stderr or result.stdout)
        return json.loads(result.stdout)

    def switch(self, action):
        return self.command(sys.executable, "-I", "-B", MODE, action)

    def render_prompt(self):
        # This renders the prompt locally. Never invoke 'exec' or start a model turn.
        items = self.command(CODEX, "debug", "prompt-input")
        tools = {
            (namespace["name"], tool["name"])
            for item in items if item["type"] == "additional_tools"
            for namespace in item["tools"]
            for tool in namespace.get("tools", [])
        }
        self.assertIn(("functions", "exec"), tools, "expected a populated tool list")
        messages = [
            (item["role"], part["text"])
            for item in items if item["type"] == "message"
            for part in item["content"] if "text" in part
        ]
        user = "\n".join(text for role, text in messages if role == "user")
        developer = "\n".join(text for role, text in messages if role == "developer")
        spawn = ("collaboration", "spawn_agent") in tools
        slots = re.findall(r"\b(\d+) available concurrency slots\b", developer)
        return user, (spawn, slots)

    def check_prompt(self, action, label, doc, default):
        user, capabilities = self.render_prompt()
        if action == "off":
            with self.subTest(check="CLI defaults"):
                self.assertEqual(capabilities, default)
            with self.subTest(check="config defaults"):
                agents = tomllib.loads(self.config.read_text(encoding="utf-8")).get("agents", {})
                self.assertEqual(AGENT_SETTINGS.intersection(agents), set())
            self.assertIn("Codex 官方标准模式", user)
            self.assertIn("已停用", user)
        else:
            self.assertEqual(capabilities, (True, ["129"]))
        self.assertIn(doc.read_bytes().decode().strip(), user)
        self.assertEqual(user.count(REQUEST), 1)
        self.assertEqual(user.count("当前档位为「"), 1)
        self.assertIn(f"当前档位为「{label}」", user)
        if doc == self.override:
            self.assertNotIn(BASE.decode(), user)
        self.assertEqual("完全不考虑 Token 消耗" in user, action == "force")

    def exercise(self, override):
        if override is not None:
            self.override.write_bytes(override)
        doc = self.override if override and override.strip() else self.base
        original = doc.read_bytes()
        # Measure the installed CLI's clean defaults before applying any mode.
        _, default = self.render_prompt()
        initial = self.switch("status")
        self.assertEqual(initial["mode"], "unset")
        self.assertEqual(Path(initial["doc"]), doc)
        self.assertEqual(self.config.read_bytes(), CONFIG)
        self.assertEqual(doc.read_bytes(), original)
        steps = (("auto", "自动追求多发"), ("off", "关闭"), ("force", "强制追求多发"), ("off", "关闭"))
        for index, (action, label) in enumerate(steps):
            with self.subTest(step=index, action=action):
                result = self.switch(action)
                self.assertEqual(result, self.switch("status"))
                self.assertEqual(result["mode"], action)
                if action == "off":
                    self.assertEqual(result["limit"], initial["limit"])
                    self.assertEqual(result["enabled"], initial["enabled"])
                else:
                    self.assertEqual(result["limit"], 128)
                    self.assertIs(result["enabled"], True)
                self.assertEqual(Path(result["doc"]), doc)
                self.assertEqual(Path(result["config"]), self.config)
                self.assertIn(CONFIG, self.config.read_bytes())
                self.assertTrue(doc.read_bytes().startswith(original))
                self.assertEqual(doc.read_bytes().count(REQUEST.encode()), 1)
                if doc == self.override:
                    self.assertEqual(self.base.read_bytes(), BASE)
                elif override is None:
                    self.assertFalse(self.override.exists())
                else:
                    self.assertEqual(self.override.read_bytes(), override)
                self.check_prompt(action, label, doc, default)

    def test_no_override(self):
        self.exercise(None)

    def test_nonempty_override(self):
        self.exercise(OVERRIDE)

    def test_existing_request_is_not_duplicated(self):
        self.base.write_bytes(BASE + b"\r\n" + REQUEST.encode())
        self.exercise(None)

    def test_empty_override(self):
        self.exercise(b"")

    def test_whitespace_override(self):
        self.exercise(b" \t\r\n")


if __name__ == "__main__":
    unittest.main()
