"""Real stdio, independent profile, no desktop or live Codex session required."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import threading
import time
import unittest


PACKAGE = Path(__file__).resolve().parents[1] / "plugins/parallel-mode"
VERSION = "2026-07-28"
VERSION_KEY = "io.modelcontextprotocol/protocolVersion"
SERVER_KEY = "io.modelcontextprotocol/serverInfo"
TOOL = "parallel_mode_status"


def request(i, method, version=VERSION, **params):
    if version:
        params["_meta"] = {VERSION_KEY: version,
                           "io.modelcontextprotocol/clientCapabilities": {},
                           "io.modelcontextprotocol/clientInfo": {"name": "fixture", "version": "1"}}
    return json.dumps(dict(jsonrpc="2.0", id=i, method=method, params=params)) + "\n"


class SharedProtocol(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(prefix="parallel-protocol-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.exe = shutil.copy(PACKAGE / "ParallelMode.exe", self.root)
        self.script = self.root / "mode.py"
        shutil.copy(PACKAGE / "mode.py", self.script)
        self.env = dict(os.environ, CODEX_HOME=str(self.root), CODEX_PARALLEL_HEADLESS="1")

    def send(self, *requests):
        p = subprocess.run([self.exe, "--mcp"], cwd=self.root, env=self.env,
                           input="".join(requests), capture_output=True, timeout=20, encoding="utf-8")
        self.assertEqual(p.returncode, 0, p.stderr)
        data = [json.loads(line) for line in p.stdout.splitlines()]
        self.assertEqual(len(data), len(requests))
        self.assertCountEqual([r["id"] for r in data], [json.loads(r)["id"] for r in requests])
        return {r["id"]: r for r in data}

    def test_stateless_discovery_and_read_only_results(self):
        replies = self.send(request("d", "server/discover"), request(2, "tools/list"),
                            request(3, "tools/call", name=TOOL), request(4, "tools/call", name="off"),
                            request(5, "ping"))
        self.assertIn("result", replies["d"], "legacy fallback creates a private process per thread")
        discovery = replies["d"]["result"]
        self.assertIn(VERSION, discovery["supportedVersions"])
        self.assertEqual(set(discovery["capabilities"]), {"tools"})
        self.assertEqual(discovery["_meta"][SERVER_KEY]["name"], "parallel-mode")
        self.assertEqual(discovery["_meta"][SERVER_KEY]["version"],
                         json.loads((PACKAGE / "plugin.json").read_text("utf-8"))["version"])
        for i in ("d", 2, 3, 5):
            self.assertEqual(replies[i]["result"]["resultType"], "complete")
        for i in ("d", 2):
            self.assertIn(replies[i]["result"]["cacheScope"], ("public", "private"))
            self.assertGreaterEqual(replies[i]["result"]["ttlMs"], 0)
        self.assertEqual([t["name"] for t in replies[2]["result"]["tools"]], [TOOL])
        self.assertEqual(json.loads(replies[3]["result"]["content"][0]["text"])["mode"], "unset")
        self.assertEqual(replies[4]["error"]["code"], -32602)
        self.assertFalse((self.root / "config.toml").exists())

    def test_unsupported_version_does_not_downgrade_or_run_helper(self):
        self.script.write_text("open('invoked', 'w').close()\n", "utf-8")
        for reply in self.send(request(1, "server/discover", "2099-01-01"),
                               request(2, "tools/call", "2099-01-01", name=TOOL)).values():
            self.assertEqual(reply["error"]["code"], -32022)
            self.assertIn(VERSION, reply["error"]["data"]["supported"])
            self.assertEqual(reply["error"]["data"]["requested"], "2099-01-01")
        self.assertFalse((self.root / "invoked").exists())

    def test_shared_burst_does_not_serialize_helpers_or_block_the_catalog(self):
        # A private, instrumented helper makes requests overlap for a known interval.
        self.script.write_text(
            "import json, time, sys\n"
            "with open('reads.txt', 'a') as out: print(sys.argv[1], file=out)\n"
            "time.sleep(.35)\n"
            "print(json.dumps(dict(mode='force', limit=128, enabled=True)))\n", "utf-8")
        calls = [request(i, "tools/call", name=TOOL) for i in range(128)]
        responses = self.send(*calls, request("list", "tools/list"))
        self.assertEqual((self.root / "reads.txt").read_text().splitlines(), ["status"])
        self.assertEqual(next(iter(responses)), "list", "slow status stalled the shared catalog")
        for i in range(128):
            self.assertEqual(json.loads(responses[i]["result"]["content"][0]["text"]),
                             {"mode": "force", "limit": 128, "enabled": True})

    def test_sequential_requests_see_changes_and_recover_from_a_failed_read(self):
        self.script.write_text(
            "from pathlib import Path\nimport json\n"
            "print(json.dumps(dict(mode=Path('mode.txt').read_text(),limit=128,enabled=True)))\n", "utf-8")
        proc = subprocess.Popen([self.exe, "--mcp"], cwd=self.root, env=self.env,
                                stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                text=True, encoding="utf-8")
        watchdog = threading.Timer(15, proc.kill)
        watchdog.start()
        try:
            for i, value in enumerate((None, "force", "auto")):
                if value:
                    (self.root / "mode.txt").write_text(value)
                proc.stdin.write(request(i, "tools/call", name=TOOL))
                proc.stdin.flush()
                reply = json.loads(proc.stdout.readline())
                self.assertEqual(reply["id"], i)
                result = reply["result"]
                self.assertEqual(result["resultType"], "complete")
                if value:
                    self.assertEqual(json.loads(result["content"][0]["text"])["mode"], value)
                else:
                    self.assertTrue(result["isError"])
        finally:
            proc.stdin.close()
            try:
                proc.wait(5)
            finally:
                watchdog.cancel()
                if proc.poll() is None:
                    proc.kill()
                    proc.wait(5)
                proc.stdout.close()
        self.assertEqual(proc.returncode, 0)

    def test_invalid_requests_do_not_start_a_private_helper(self):
        self.script.write_text("open('invoked', 'w').close()\n", encoding="utf-8")
        invalid = [
            request(1, "tools/call", 3, name=TOOL),
            request(2, "tools/call", name=TOOL, arguments={"mode": "off"}),
            request(3, "tools/call", name=TOOL).replace('"2.0"', '"1.0"'),
            request(True, "tools/call", name=TOOL),
        ]
        p = subprocess.run([self.exe, "--mcp"], cwd=self.root, env=self.env,
                           input="".join(invalid), capture_output=True, timeout=8, encoding="utf-8")
        self.assertEqual(p.returncode, 0, p.stderr)
        replies = [json.loads(line) for line in p.stdout.splitlines()]
        self.assertCountEqual([r["id"] for r in replies], [1, 2, 3, None])
        self.assertTrue(all("error" in r for r in replies))
        self.assertFalse((self.root / "invoked").exists())

    def test_closed_input_releases_a_stalled_reader_and_its_worker(self):
        self.script.write_text(
            "from pathlib import Path\nimport time,os\n"
            "Path('running').write_text(str(os.getpid()))\n"
            "time.sleep(5)\nPath('orphan').touch()\n", encoding="utf-8")
        with subprocess.Popen([self.exe, "--mcp"], cwd=self.root, env=self.env,
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              text=True, encoding="utf-8") as proc:
            proc.stdin.write(request("abandoned", "tools/call", name=TOOL))
            proc.stdin.flush()
            deadline = time.monotonic() + 4
            while not (self.root / "running").exists() and time.monotonic() < deadline:
                time.sleep(.02)
            self.assertTrue((self.root / "running").exists())
            then = time.monotonic()
            proc.stdin.close()
            proc.wait(10)
            self.assertEqual(proc.returncode, 0)
            self.assertLess(time.monotonic() - then, 4, "EOF kept an abandoned read alive")
            self.assertFalse((self.root / "orphan").exists())
            pid = (self.root / "running").read_text()
            state = subprocess.check_output(["pwsh.exe", "-NoProfile", "-NonInteractive", "-Command",
                                             f"[bool](Get-Process -Id {int(pid)} -ErrorAction Ignore)"],
                                            timeout=8, text=True, creationflags=subprocess.CREATE_NO_WINDOW)
            self.assertEqual(state.strip(), "False")

    def test_closed_input_exits_when_peer_leaves_output_open_but_stops_reading(self):
        self.script.write_text("import json\nprint(json.dumps(dict(mode='force', limit=128, enabled=True)))\n",
                               encoding="utf-8")
        with subprocess.Popen([self.exe, "--mcp"], cwd=self.root, env=self.env,
                              stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                              text=True, encoding="utf-8") as proc:
            watchdog = threading.Timer(7, proc.kill)
            watchdog.start()
            try:
                # One large reply exceeds the Windows pipe capacity.
                proc.stdin.write(request("x" * 90000, "tools/call", name=TOOL))
                proc.stdin.close()
                try:
                    proc.wait(5)
                    self.assertEqual(proc.returncode, 0)
                except subprocess.TimeoutExpired:
                    self.fail("a full response pipe kept the plugin process alive after EOF")
            finally:
                watchdog.cancel()
                if proc.poll() is None:
                    proc.kill()
                    proc.wait(4)
