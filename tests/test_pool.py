"""Offline regression for Codex app-server's shared stdio MCP transport.

Set CODEX_PARALLEL_CODEX_EXE to the absolute path of app/resources/codex.exe
to test the desktop CLI. CODEX_PARALLEL_TEST_THREADS defaults to 4 (max 128).
"""
import json
import os
from pathlib import Path
import queue
import shutil
import subprocess
import tempfile
import threading
import time
import unittest


PACKAGE = Path(__file__).resolve().parents[1] / "plugins" / "parallel-mode"
CODEX = os.environ.get("CODEX_PARALLEL_CODEX_EXE") or shutil.which("codex.exe")
OFFLINE = "http://127.0.0.1:1"


def isolated_environment(root, home):
    keep = ("SystemRoot", "WINDIR", "PATH", "PATHEXT", "ComSpec")
    env = {key: os.environ[key] for key in keep if key in os.environ}
    for key in ("USERPROFILE", "HOME", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP"):
        env[key] = str(root)
    env.update(CODEX_HOME=str(home), CODEX_PARALLEL_HEADLESS="1",
               HTTP_PROXY=OFFLINE, HTTPS_PROXY=OFFLINE, ALL_PROXY=OFFLINE,
               CODEX_SANDBOX_NETWORK_DISABLED="1")
    return env


def plugin_pids(exe, env, expected):
    # Filter by the private copy, even if the desktop plugin is also running.
    command = ("@(Get-Process -Name ParallelMode -ErrorAction SilentlyContinue) | "
               "Where-Object { $_.Path -eq $env:TEST_PLUGIN } | "
               "ForEach-Object { $_.Id }")
    deadline = time.monotonic() + 5
    while True:
        result = subprocess.run(
            ["pwsh.exe", "-NoProfile", "-NonInteractive", "-Command", command],
            env=dict(env, TEST_PLUGIN=str(exe)), cwd=exe.parent, capture_output=True,
            timeout=10, check=True, creationflags=subprocess.CREATE_NO_WINDOW,
        )
        pids = sorted(map(int, result.stdout.split()))
        if len(pids) == expected or time.monotonic() >= deadline:
            return pids
        time.sleep(0.1)


class AppServer:
    """One real host. Only start ephemeral threads and call the local status tool."""

    def __init__(self, proc):
        self.proc = proc
        self.replies = queue.Queue()
        self.request_id = 0
        self.reader = threading.Thread(target=self.read, daemon=True)
        self.reader.start()

    def read(self):
        try:
            for line in self.proc.stdout:
                self.replies.put(json.loads(line))
        finally:
            self.replies.put(None)

    def send(self, method, **params):
        message = dict(method=method, params=params)
        if method != "initialized":
            self.request_id += 1
            message["id"] = self.request_id
        self.proc.stdin.write(json.dumps(message) + "\n")
        self.proc.stdin.flush()
        if "id" not in message:
            return
        deadline = time.monotonic() + 30
        while True:
            try:
                reply = self.replies.get(timeout=max(0, deadline - time.monotonic()))
            except queue.Empty:
                raise AssertionError(f"{method} timed out") from None
            if reply is None:
                raise AssertionError(f"app-server closed during {method}")
            if reply.get("id") == self.request_id and "method" not in reply:
                if "error" in reply:
                    raise AssertionError(f"{method}: {reply['error']}")
                return reply["result"]


@unittest.skipUnless(os.name == "nt" and CODEX, "requires Windows and codex.exe")
class SharedTransport(unittest.TestCase):
    def status(self, app, thread):
        result = app.send("mcpServer/tool/call", threadId=thread, server="parallel_mode",
                          tool="parallel_mode_status", arguments={})
        self.assertFalse(result.get("isError"), result)
        self.assertEqual(json.loads(result["content"][0]["text"]),
                         {"mode": "unset", "limit": 17, "enabled": True})

    def test_threads_share_one_process_until_host_exit(self):
        count = int(os.environ.get("CODEX_PARALLEL_TEST_THREADS", "4"))
        self.assertTrue(2 <= count <= 128, "choose between 2 and 128 threads")
        self.assertTrue(Path(CODEX).is_absolute(), "use an absolute codex.exe path")
        # The desktop package also ships a GUI executable with the same name.
        with open(CODEX, "rb") as binary:
            binary.seek(60)
            pe = int.from_bytes(binary.read(4), "little")
            binary.seek(pe + 92)  # PE signature + COFF header + Subsystem offset
            self.assertEqual(binary.read(2), b"\x03\x00", "expected a console CLI")
        with tempfile.TemporaryDirectory(prefix="parallel-pool-") as directory:
            root = Path(directory).resolve()
            home, work = root / "home", root / "work"
            home.mkdir()
            work.mkdir()
            exe = Path(shutil.copy2(PACKAGE / "ParallelMode.exe", root))
            shutil.copy2(PACKAGE / "mode.py", root)
            env = isolated_environment(root, home)
            (home / "config.toml").write_text(
                f'openai_base_url = "{OFFLINE}/v1"\n'
                '[agents]\nmax_concurrent_threads_per_session = 17\n'
                '[mcp_servers.parallel_mode]\nrequired = true\n'
                f'command = {json.dumps(str(exe))}\nargs = ["--mcp"]\n'
                f'env = {{CODEX_HOME={json.dumps(str(home))},CODEX_PARALLEL_HEADLESS="1"}}\n',
                encoding="utf-8",
            )
            with subprocess.Popen(
                [CODEX, "app-server", "--stdio"], env=env, cwd=work,
                stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                text=True, encoding="utf-8", creationflags=subprocess.CREATE_NO_WINDOW,
            ) as proc:
                app = AppServer(proc)
                try:
                    app.send("initialize", clientInfo={"name": "pool_test", "version": "1"},
                             capabilities={"experimentalApi": True})
                    app.send("initialized")
                    threads = []
                    for _ in range(count):
                        result = app.send("thread/start", cwd=str(work), ephemeral=True,
                                          approvalPolicy="never")
                        thread = result["thread"]["id"]
                        threads.append(thread)
                        self.status(app, thread)
                    self.assertEqual(len(set(threads)), count)
                    loaded = plugin_pids(exe, env, expected=1)
                    for thread in threads[:-1]:
                        reply = app.send("thread/unsubscribe", threadId=thread)
                        self.assertEqual(reply["status"], "unsubscribed")
                    self.status(app, threads[-1])
                    survivor = plugin_pids(exe, env, expected=1)
                    # Leave the last subscription open to exercise host teardown.
                finally:
                    proc.stdin.close()
                    try:
                        proc.wait(timeout=15)
                    except subprocess.TimeoutExpired:
                        proc.kill()
                        proc.wait(timeout=5)
                        raise
                    finally:
                        app.reader.join(timeout=5)
                        self.assertEqual(plugin_pids(exe, env, expected=0), [],
                                         "temporary MCP process survived host exit")
            self.assertEqual(proc.returncode, 0)
            self.assertEqual(len(loaded), 1, f"{count} subscribed threads, PIDs {loaded}, "
                             f"remaining after {count - 1} unsubscribes {survivor}")
            self.assertEqual(survivor, loaded, "unsubscribing peers replaced the shared server")


if __name__ == "__main__":
    unittest.main()
