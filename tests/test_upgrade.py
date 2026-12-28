"""Run the installer and local plugin CLI with a private desktop, profile and cache."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest

ROOT = Path(__file__).resolve().parents[1]
CODEX = shutil.which("codex.exe")
PWSH = shutil.which("pwsh.exe")
PLUGIN = "parallel-mode@local-parallel"
SHORTCUT = "Codex 子代理并行模式.lnk"


@unittest.skipUnless(os.name == "nt" and CODEX and PWSH, "Windows, PowerShell 7 and Codex required")
class UpgradeTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="parallel-upgrade-")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.source = self.root / "安装 包"
        self.home = self.root / "codex home"
        self.local = self.root / "local"
        self.desktop = self.root / "桌面"
        self.link = self.desktop / SHORTCUT
        self.store = self.local / "CodexParallelMode"
        self.package = self.store / "plugins" / "parallel-mode"
        self.config = self.home / "config.toml"
        self.doc = self.home / "AGENTS.md"
        for path in (self.home, self.local, self.desktop, self.root / "tmp", self.root / "app"):
            path.mkdir()
        for name in (".agents", "plugins"):
            shutil.copytree(ROOT / name, self.source / name,
                            ignore=shutil.ignore_patterns("*.exe", "__pycache__"))
        shutil.copyfile(ROOT / "install.ps1", self.source / "install.ps1")
        # Neither CLI installation nor inspection should execute a plugin.
        (self.source / "plugins/parallel-mode/ParallelMode.exe").write_bytes(b"new package")
        self.doc.write_bytes(b"# original user rules\r\n")
        self.config.write_bytes(b"# keep\n[agents]\ndefault_subagent_model = 'demo'\n")
        self.env = {k: os.environ[k] for k in ("SystemRoot", "WINDIR", "PATH", "PATHEXT", "ComSpec")}
        self.env.update(
            USERPROFILE=str(self.root), HOME=str(self.root), CODEX_HOME=str(self.home),
            LOCALAPPDATA=str(self.local), APPDATA=str(self.root / "app"),
            TMP=str(self.root / "tmp"), TEMP=str(self.root / "tmp"),
            CODEX_PARALLEL_HEADLESS="1", CODEX_SANDBOX_NETWORK_DISABLED="1",
            HTTP_PROXY="http://127.0.0.1:1", HTTPS_PROXY="http://127.0.0.1:1",
            ALL_PROXY="http://127.0.0.1:1", POWERSHELL_TELEMETRY_OPTOUT="1",
            TEST_LINK=str(self.link), TEST_PYTHON=sys.executable, TEST_DESKTOP=str(self.desktop),
        )

    def command(self, *args):
        proc = subprocess.run(args, cwd=self.source, env=self.env, stdin=subprocess.DEVNULL,
                              capture_output=True, encoding="utf-8", timeout=30)
        self.assertEqual(proc.returncode, 0, proc.stderr or proc.stdout)
        return proc.stdout

    def ps(self, script):
        return self.command(PWSH, "-NoProfile", "-NonInteractive", "-Command",
                            "$ErrorActionPreference='Stop'; " + script)

    def shortcut(self, target):
        self.env["TEST_TARGET"] = str(target)
        self.ps("$link=(New-Object -ComObject WScript.Shell).CreateShortcut($env:TEST_LINK);"
                "$link.TargetPath=$env:TEST_TARGET; $link.Arguments='--panel'; $link.Save()")

    def legacy(self, mode):
        for name in (".agents", "plugins"):
            shutil.copytree(self.source / name, self.store / name)
        manifest = self.package / "plugin.json"
        metadata = json.loads(manifest.read_text("utf-8"))
        metadata["version"] = "1.0.0"
        manifest.write_text(json.dumps(metadata), "utf-8")
        (self.package / "ParallelMode.exe").write_bytes(b"legacy")
        self.command(CODEX, "plugin", "marketplace", "add", self.store, "--json")
        result = json.loads(self.command(CODEX, "plugin", "add", PLUGIN, "--json"))
        self.assertEqual(result["version"], "1.0.0")
        if mode:
            self.command(sys.executable, "-I", "-B", self.package / "mode.py", mode)

    def install(self, flags=""):
        output = self.ps("& .\\install.ps1 -DesktopDirectory $env:TEST_DESKTOP "
                         "-PythonPath $env:TEST_PYTHON " + flags + " | ConvertTo-Json -Compress")
        result = json.loads(output)
        cache = Path(result["Installed"])
        self.assertEqual(cache, self.home / "plugins/cache/local-parallel/parallel-mode/1.2.1")
        for folder in (self.package, cache):
            self.assertEqual((folder / "ParallelMode.exe").read_bytes(), b"new package")
            meta = json.loads((folder / "plugin.json").read_text("utf-8"))
            self.assertEqual(meta["version"], "1.2.1")
        return result

    def test_upgrade_removes_only_legacy_shortcut_and_preserves_force(self):
        self.legacy("force")
        self.shortcut(self.package / "ParallelMode.exe")
        other = self.desktop / "unrelated.lnk"
        other.write_bytes(b"unrelated")
        settings = self.config.read_bytes(), self.doc.read_bytes()
        result = self.install()
        self.assertEqual(result["Mode"], "force")
        self.assertIs(result["RemovedLegacyShortcut"], True)
        self.assertFalse(self.link.exists())
        self.assertEqual(other.read_bytes(), b"unrelated")
        self.assertEqual(settings, (self.config.read_bytes(), self.doc.read_bytes()))
        servers = json.loads(self.command(CODEX, "mcp", "list", "--json"))
        server = next(item for item in servers if item["name"] == "parallel_mode")
        self.assertEqual(Path(server["transport"]["command"]), Path(result["Installed"]) / "ParallelMode.exe")
        self.assertEqual(server["transport"]["args"], ["--mcp"])

    def test_same_name_foreign_shortcut_and_disabled_plugin_survive(self):
        self.legacy("off")
        target = self.root / "ParallelMode.exe"
        target.write_bytes(b"foreign executable")
        self.shortcut(target)
        original = self.link.read_bytes()
        config = self.config.read_text("utf-8").replace("enabled = true", "enabled = false # keep")
        self.config.write_bytes(config.replace("\n", "\r\n").encode())
        settings = self.config.read_bytes(), self.doc.read_bytes()
        result = self.install()
        self.assertEqual(result["Mode"], "off")
        self.assertIs(result["RemovedLegacyShortcut"], False)
        self.assertEqual(settings, (self.config.read_bytes(), self.doc.read_bytes()))
        self.assertEqual(self.link.read_bytes(), original)

    def test_reinstall_leaves_unset_preferences_alone(self):
        self.legacy(None)
        settings = self.config.read_bytes(), self.doc.read_bytes()
        self.assertEqual(self.install()["Mode"], "unset")
        self.assertEqual(settings, (self.config.read_bytes(), self.doc.read_bytes()))
        self.assertFalse(self.link.exists())

    def test_upgrade_keeps_running_legacy_server_and_its_original_helper(self):
        self.legacy("force")
        cache = self.home / "plugins/cache/local-parallel/parallel-mode/1.0.0"
        exe = cache / "ParallelMode.exe"
        shutil.copyfile(ROOT / "plugins/parallel-mode/ParallelMode.exe", exe)
        script = cache / "mode.py"
        original = script.read_bytes() + b"\n# legacy helper 1.0.0\r\n"
        script.write_bytes(original)  # Replacing this with the new helper also breaks the contract.

        with subprocess.Popen([exe, "--mcp"], cwd=cache, env=self.env, stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE, encoding="utf-8") as proc:
            def status(i):
                request = dict(jsonrpc="2.0", id=i, method="tools/call",
                               params={"name": "parallel_mode_status"})
                proc.stdin.write(json.dumps(request) + "\n")
                proc.stdin.flush()
                reply = json.loads(proc.stdout.readline())
                self.assertEqual(reply["id"], i)
                self.assertFalse(reply["result"].get("isError"), reply)
                return json.loads(reply["result"]["content"][0]["text"])["mode"]

            watchdog = threading.Timer(45, proc.kill)
            watchdog.start()
            try:
                self.assertEqual(status(1), "force")
                self.assertEqual(self.install()["Mode"], "force")
                with self.subTest("legacy helper"):
                    self.assertTrue(script.is_file(), f"upgrade removed {script}")
                    self.assertEqual(script.read_bytes(), original)
                with self.subTest("same server after upgrade"):
                    self.assertEqual(status(2), "force")
            finally:
                proc.stdin.close()
                try:
                    proc.wait(timeout=5)
                finally:
                    watchdog.cancel()
                    if proc.poll() is None:
                        proc.kill()
        self.assertEqual(proc.returncode, 0)

    def test_fresh_install_and_reinstall_never_create_shortcuts(self):
        result = self.install()
        self.assertEqual(result["Mode"], "auto")
        self.assertEqual(list(self.desktop.iterdir()), [])
        # Re-adding a running cache entry through the CLI fails on Windows.
        with (Path(result["Installed"]) / "ParallelMode.exe").open("rb"):
            self.assertEqual(self.install("-NoShortcut")["Mode"], "auto")
            self.assertEqual(self.install()["Mode"], "auto")
        self.assertEqual(list(self.desktop.iterdir()), [])

    def test_locked_legacy_launcher_does_not_publish_new_manifest(self):
        self.legacy("auto")
        launcher = self.package / "ParallelMode.exe"
        self.shortcut(launcher)
        before = self.config.read_bytes(), self.doc.read_bytes(), self.link.read_bytes()
        output = self.ps(
            "$lock=[IO.File]::Open($env:TEST_TARGET,'Open','Read','Read');"
            "try { & .\\install.ps1 -DesktopDirectory $env:TEST_DESKTOP "
            "-PythonPath $env:TEST_PYTHON } catch { $_.Exception.Message } finally { $lock.Dispose() }")
        self.assertIn("ParallelMode.exe", output)
        self.assertEqual(launcher.read_bytes(), b"legacy")
        self.assertEqual(json.loads((self.package / "plugin.json").read_text("utf-8"))["version"], "1.0.0")
        self.assertEqual(before, (self.config.read_bytes(), self.doc.read_bytes(), self.link.read_bytes()))


if __name__ == "__main__":
    unittest.main()
