"""Exercise the actual winexe and worker in a private Windows profile."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import threading
import time
import unittest

PROJECT = Path(__file__).resolve().parents[1]


class SettingsIO(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        tmp = tempfile.TemporaryDirectory(prefix="parallel-io-fixture-")
        cls.addClassCleanup(tmp.cleanup)
        cls.runner = Path(tmp.name) / "IoHarness.exe"
        framework = Path(os.environ["WINDIR"]) / "Microsoft.NET/Framework64/v4.0.30319"
        args = [framework / "csc.exe", "/nologo", "/platform:x64", "/codepage:65001",
                f"/lib:{framework / 'WPF'}",
                "/r:PresentationCore.dll,PresentationFramework.dll,WindowsBase.dll,System.Xaml.dll",
                f"/out:{cls.runner}", PROJECT / "tests/IoHarness.cs"]
        subprocess.run(args, check=True, timeout=20)

    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="parallel-io-")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.home = self.root / "本机 配置"
        self.home.mkdir()
        self.env = dict(os.environ, CODEX_HOME=str(self.home), CODEX_PARALLEL_HEADLESS="1")
        self.runner_path = Path(shutil.copy(self.runner, self.root))
        package = PROJECT / "plugins/parallel-mode"
        for file in ("ParallelMode.exe", "mode.py"):
            shutil.copy(package / file, self.root)

    def run_action(self, action, timeout=8):
        return subprocess.run([self.runner_path, action], cwd=self.root, env=self.env,
                              stdin=subprocess.DEVNULL, capture_output=True, encoding="utf8", timeout=timeout)

    def test_mcp_waiting_for_next_message_does_not_block_settings(self):
        with subprocess.Popen([self.runner_path, "session"], cwd=self.root, env=self.env,
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                              encoding="utf8") as proc:
            lines = []
            done = threading.Event()

            def collect():
                for line in proc.stderr:
                    lines.append(line.strip())
                    if lines[-1] == "DONE":
                        done.set()

            reader = threading.Thread(target=collect, daemon=True)
            reader.start()
            try:
                # No protocol input until every settings operation has completed.
                ready = done.wait(6)
                proc.stdin.write('{"id":17,"method":"ping"}\n')
                proc.stdin.close()
                proc.wait(timeout=8)
                reader.join(3)
                self.assertTrue(ready, "configuration blocked on MCP stdin until ping")
                self.assertEqual(lines, ["status=unset", "auto=auto", "status=auto", "force=force",
                                         "status=force", "off=off", "status=off", "DONE"])
                self.assertEqual(json.loads(proc.stdout.read())["id"], 17)
                self.assertEqual(proc.returncode, 0)
            finally:
                if proc.poll() is None:
                    proc.kill()
                    proc.wait(timeout=3)

    def test_delayed_write_does_not_block_or_allow_a_second_click(self):
        (self.root / "mode.py").write_text(
            "import time\ntime.sleep(.85)\nprint('{\"mode\":\"auto\"}')\n", encoding="utf8")
        result = self.run_action("ui")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_slow_initial_read_does_not_block_overlay_startup(self):
        (self.root / "mode.py").write_text(
            "import time\ntime.sleep(1.15)\nprint('{\"mode\":\"off\"}')\n", encoding="utf8")
        result = self.run_action("startup")
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)

    def test_timeout_stops_worker_before_a_late_write(self):
        (self.root / "mode.py").write_text(
            "from pathlib import Path\nimport time\nPath('started').touch()\n"
            "time.sleep(16.5)\nPath('late-write').touch()\n", encoding="utf8")
        result = self.run_action("auto", 24)
        self.assertTrue((self.root / "started").exists())
        self.assertEqual(result.stdout.strip(), "TimeoutException")
        # The old 15-second timeout left the helper running for another 1.5s.
        time.sleep(2.15)
        self.assertFalse((self.root / "late-write").exists(), "a timed-out writer ran after the error")

    def test_timeout_after_commit_rechecks_without_replaying(self):
        # Lose only the reply. The real helper must have committed once before
        # the UI can display the new mode, and must not replay the command.
        (self.root / "mode.py").rename(self.root / "real_mode.py")
        (self.root / "mode.py").write_text(
            "import sys, time, runpy\nfrom pathlib import Path\n"
            "action=sys.argv[1]\n"
            "with open('calls.txt','a') as log: print(action, file=log)\n"
            "real = runpy.run_path(str(Path(__file__).with_name('real_mode.py')))\n"
            "if real['main'](): sys.exit(1)\n"
            "if action=='auto': time.sleep(20)\n", encoding="utf8")
        result = self.run_action("ui", 27)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.assertEqual((self.root / "calls.txt").read_text().splitlines(), ["auto", "status"])
        self.assertIn("当前档位为「自动追求多发」", (self.home / "AGENTS.md").read_text("utf8"))


if __name__ == "__main__":
    unittest.main()
